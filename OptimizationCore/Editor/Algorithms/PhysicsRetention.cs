using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using SHIKI.AvatarOptimization.Safety;
using UnityEditor;
using UnityEngine;

namespace SHIKI.AvatarOptimization
{
    internal enum PhysicsDriverKind
    {
        Unknown = 0,
        PhysBone = 1,
        Portable = 2,
        DynamicBone = 3,
        VrmSpringBone = 4,
        Vrm10Spring = 5
    }

    internal sealed class PhysicsDriver
    {
        public Component component;
        public PhysicsDriverKind kind;
        public int springIndex = -1;
        public List<Transform> roots = new List<Transform>();
        public HashSet<Transform> ignored = new HashSet<Transform>();
        public List<Component> colliders = new List<Component>();
        public List<Transform> colliderRoots = new List<Transform>();
        public List<Transform> extraRefs = new List<Transform>();
        public bool includeDescendants = true;
        public bool endpointNonZero;
        internal List<Transform> range;
    }

    internal sealed class PhysicsReadContext
    {
        public bool Unreadable;
        public readonly List<string> Problems = new List<string>();

        public void Fail(string problem)
        {
            Unreadable = true;
            if (Problems.Count < 8 && !string.IsNullOrEmpty(problem)) Problems.Add(problem);
        }
    }

    internal sealed class PhysicsProtectionResult
    {
        public readonly List<PhysicsDriver> AliveDrivers = new List<PhysicsDriver>();
        public readonly List<Component> AliveComponents = new List<Component>();
        public bool Unreadable;
        public string FailureReason;
    }

    internal sealed class PhysicsSettingSnapshot
    {
        public int componentId;
        public int springIndex;
        public string name;
        public PhysicsDriverKind kind;
        public bool wasMovable;
        public PhysicsDriver driver;
        public List<int> colliderIds = new List<int>();
        public List<int> targetIds = new List<int>();
    }

    internal sealed class PhysicsRetentionSnapshot
    {
        public bool Unreadable;
        public readonly List<PhysicsSettingSnapshot> Settings = new List<PhysicsSettingSnapshot>();
    }

    internal static class PhysicsRetention
    {
        internal const string ScanSkippedCode = "PHYSICS_RETENTION_SCAN_SKIPPED";
        internal const string LostCode = "PHYSBONE_LOST";
        internal const string EmptyCode = "PHYSBONE_EMPTY";
        internal const string ColliderLostCode = "PHYSBONE_COLLIDER_LOST";

        private const float EndpointToleranceSqr = 1e-10f;
        private static readonly string[] DynamicBoneRootNames = { "m_Root", "m_root", "rootTransform" };
        private static readonly string[] ColliderRootNames = { "rootTransform", "m_root", "m_Root" };

        internal static bool IsPhysicsComponent(Component component) =>
            component && (IsPhysicsDriverType(component.GetType()) ||
                          IsPhysicsColliderType(component.GetType()) ||
                          IsPhysicsAuxiliaryType(component.GetType()));

        internal static bool IsPhysicsSourceName(string source)
        {
            if (string.IsNullOrEmpty(source)) return false;
            if (source.IndexOf("SpringBone", StringComparison.OrdinalIgnoreCase) >= 0) return true;
            switch (source)
            {
                case "VRCPhysBone":
                case "VRCPhysBoneCollider":
                case "DynamicBone":
                case "DynamicBoneCollider":
                case "DynamicBoneColliderBase":
                case "DynamicBonePlaneCollider":
                case "PortableDynamicBone":
                case "PortableDynamicBoneCollider":
                case "AvatarTransmute.PortableDynamicBone":
                case "Vrm10Instance":
                    return true;
                default:
                    return false;
            }
        }

        private static bool IsPhysicsDriverType(Type type)
        {
            string name = type.Name;
            string fullName = type.FullName ?? "";
            return name == "VRCPhysBone" ||
                   name == "DynamicBone" ||
                   name == "VRMSpringBone" ||
                   name == "PortableDynamicBone" ||
                   fullName == CorePhysicsConstants.PortableDynamicBoneFullName ||
                   fullName == "nadena.dev.ndmf.multiplatform.components.PortableDynamicBone" ||
                   fullName == "UniVRM10.Vrm10Instance";
        }

        private static bool IsPhysicsColliderType(Type type)
        {
            string name = type.Name;
            string fullName = type.FullName ?? "";
            return name == "VRCPhysBoneCollider" ||
                   name == "DynamicBoneCollider" ||
                   name == "DynamicBoneColliderBase" ||
                   name == "DynamicBonePlaneCollider" ||
                   name == "PortableDynamicBoneCollider" ||
                   fullName == "nadena.dev.ndmf.multiplatform.components.PortableDynamicBoneCollider" ||
                   name == "VRMSpringBoneColliderGroup" ||
                   name == "VRM10SpringBoneCollider" ||
                   name == "VRM10SpringBoneColliderGroup";
        }

        private static bool IsPhysicsAuxiliaryType(Type type)
        {
            string name = type.Name;
            return name == "VRM10SpringBoneJoint";
        }

        internal static void CollectProtectedContent(GameObject root, AvatarReferenceGraph graph,
            bool conservativeReferenceProtection, bool removeHiddenObjects, bool preserveBlendShapes,
            HashSet<Transform> retained, HashSet<Transform> live, Action<Transform> protect,
            Action<Transform> protectKeptRenderer = null, CancellationToken cancellationToken = default)
        {
            if (!root) return;
            protect(root.transform);
            live.Add(root.transform);

            CollectKeptRendererContent(root, graph, removeHiddenObjects, preserveBlendShapes,
                live, protect, protectKeptRenderer, cancellationToken);

            if (conservativeReferenceProtection && graph != null)
            {
                foreach (var entry in graph.AllProtections)
                {
                    if (entry == null || entry.Scope != ProtectionScope.BoneTransform) continue;
                    if (!(entry.Target is Transform target) || !target) continue;
                    string src = entry.Source ?? "";
                    if (src.StartsWith("SkinnedMeshRenderer:", StringComparison.Ordinal)) continue;
                    if (IsPhysicsSourceName(src)) continue;
                    protect(target);
                    live.Add(target);
                }
            }

            var transforms = root.GetComponentsInChildren<Transform>(true);
            for (int tIndex = 0; tIndex < transforms.Length; tIndex++)
            {
                if ((tIndex & 255) == 0) cancellationToken.ThrowIfCancellationRequested();
                var t = transforms[tIndex];
                if (!t || t == root.transform) continue;
                var comps = t.GetComponents<Component>();
                for (int i = 0; i < comps.Length; i++)
                {
                    var c = comps[i];
                    if (!c || c is Transform) continue;
                    if (IsPhysicsComponent(c)) continue;
                    if (c is Renderer || c is MeshFilter) continue;
                    protect(t);
                    live.Add(t);
                    break;
                }
            }
        }

        internal static void CollectKeptRendererContent(GameObject root, AvatarReferenceGraph graph,
            bool removeHiddenObjects, bool preserveBlendShapes, HashSet<Transform> live,
            Action<Transform> protect, Action<Transform> protectKeptRenderer = null,
            CancellationToken cancellationToken = default)
        {
            if (!root) return;
            var renderers = root.GetComponentsInChildren<Renderer>(true);
            for (int index = 0; index < renderers.Length; index++)
            {
                if ((index & 127) == 0) cancellationToken.ThrowIfCancellationRequested();
                var renderer = renderers[index];
                if (!renderer) continue;
                if (HiddenRendererPolicy.IsRemoved(renderer, root, graph, removeHiddenObjects, preserveBlendShapes))
                    continue;
                ProtectRendererContent(renderer, live, protect, protectKeptRenderer);
            }

            var animators = root.GetComponentsInChildren<Animator>(true);
            for (int a = 0; a < animators.Length; a++)
            {
                if ((a & 7) == 0) cancellationToken.ThrowIfCancellationRequested();
                var animator = animators[a];
                if (!animator || !animator.isHuman) continue;
                for (int i = 0; i < (int)HumanBodyBones.LastBone; i++)
                {
                    Transform bone = null;
                    try { bone = animator.GetBoneTransform((HumanBodyBones)i); }
                    catch { /* An unassigned optional humanoid bone is simply skipped. */ }
                    if (!bone) continue;
                    protect(bone);
                    protectKeptRenderer?.Invoke(bone);
                    live.Add(bone);
                }
            }
        }

        private static void ProtectRendererContent(Renderer renderer, HashSet<Transform> live,
            Action<Transform> protect, Action<Transform> protectKeptRenderer)
        {
            protect(renderer.transform);
            protectKeptRenderer?.Invoke(renderer.transform);
            live.Add(renderer.transform);
            if (!(renderer is SkinnedMeshRenderer skin)) return;
            if (skin.rootBone)
            {
                protect(skin.rootBone);
                protectKeptRenderer?.Invoke(skin.rootBone);
                live.Add(skin.rootBone);
            }
            var bones = skin.bones;
            if (bones == null) return;
            for (int i = 0; i < bones.Length; i++)
            {
                var bone = bones[i];
                if (!bone) continue;
                protect(bone);
                protectKeptRenderer?.Invoke(bone);
                live.Add(bone);
            }
        }

        internal static PhysicsProtectionResult ProtectLivePhysics(GameObject root, HashSet<Transform> retained,
            HashSet<Transform> live, Action<Transform> protect, CancellationToken cancellationToken = default)
        {
            var result = new PhysicsProtectionResult();
            if (!root || retained == null || live == null || protect == null) return result;

            var context = new PhysicsReadContext();
            var drivers = CollectDrivers(root, context, cancellationToken);
            if (context.Unreadable)
            {
                result.Unreadable = true;
                result.FailureReason = string.Join("; ", context.Problems.Take(3));
                return result;
            }
            if (drivers.Count == 0) return result;

            EnsureRanges(drivers);
            var reverse = new Dictionary<Transform, List<int>>();
            for (int i = 0; i < drivers.Count; i++)
            {
                var range = drivers[i].range;
                for (int r = 0; r < range.Count; r++)
                {
                    var t = range[r];
                    if (!t) continue;
                    if (!reverse.TryGetValue(t, out var list))
                    {
                        list = new List<int>(1);
                        reverse[t] = list;
                    }
                    list.Add(i);
                }
            }

            var alive = new bool[drivers.Count];
            var pending = new Queue<int>();
            void Activate(int index)
            {
                if (alive[index]) return;
                alive[index] = true;
                pending.Enqueue(index);
            }
            void MarkLiveTransform(Transform t)
            {
                if (!t) return;
                if (reverse.TryGetValue(t, out var list))
                    for (int i = 0; i < list.Count; i++) Activate(list[i]);
                // Explicit-joint drivers (includeDescendants == false) also stay alive when one of
                // their joints is an ancestor of kept content. Descendant drivers already include
                // their subtree in the range, so ancestor matching is not extended to them.
                for (var ancestor = t.parent; ancestor; ancestor = ancestor.parent)
                {
                    if (!reverse.TryGetValue(ancestor, out var ancestorList)) continue;
                    for (int i = 0; i < ancestorList.Count; i++)
                    {
                        int index = ancestorList[i];
                        if (drivers[index].includeDescendants) continue;
                        Activate(index);
                    }
                }
            }
            Action<Transform> markLive = t =>
            {
                if (!t || !live.Add(t)) return;
                MarkLiveTransform(t);
            };

            var initialLive = new List<Transform>(live);
            for (int i = 0; i < initialLive.Count; i++) MarkLiveTransform(initialLive[i]);

            while (pending.Count > 0)
            {
                cancellationToken.ThrowIfCancellationRequested();
                int index = pending.Dequeue();
                var driver = drivers[index];
                result.AliveDrivers.Add(driver);
                result.AliveComponents.Add(driver.component);
                ProtectDriver(driver, protect, markLive);
            }
            return result;
        }

        internal static int CountLivePhysBones(GameObject root, AvatarReferenceGraph graph, OptimizationConfig config)
        {
            if (!root) return 0;
            var retained = new HashSet<Transform> { root.transform };
            var live = new HashSet<Transform>();
            Action<Transform> protect = t =>
            {
                while (t && (t == root.transform || t.IsChildOf(root.transform)))
                {
                    if (!retained.Add(t)) break;
                    if (t == root.transform) break;
                    t = t.parent;
                }
            };
            CollectProtectedContent(root, graph,
                config != null && config.conservativeReferenceProtection,
                config == null || config.removeHiddenObjects,
                false,
                retained, live, protect);
            var protection = ProtectLivePhysics(root, retained, live, protect);
            var counted = new HashSet<Component>();
            foreach (var driver in protection.AliveDrivers)
            {
                var component = driver.component;
                if (!component || !CoreAvatarAnalyzer.IsEnabled(component)) continue;
                if (component.GetType().Name == CorePhysicsConstants.VrcPhysBoneSimpleName ||
                    (component.GetType().FullName ?? "") == CorePhysicsConstants.PortableDynamicBoneFullName)
                    counted.Add(component);
            }
            return counted.Count;
        }

        internal static PhysicsRetentionSnapshot CaptureSnapshot(GameObject root, AvatarReferenceGraph graph,
            OptimizationConfig config, OptimizationReport report, CancellationToken cancellationToken = default)
        {
            var snapshot = new PhysicsRetentionSnapshot();
            if (!root) return snapshot;
            cancellationToken.ThrowIfCancellationRequested();

            var retained = new HashSet<Transform> { root.transform };
            var live = new HashSet<Transform>();
            Action<Transform> protect = t =>
            {
                while (t && (t == root.transform || t.IsChildOf(root.transform)))
                {
                    if (!retained.Add(t)) break;
                    if (t == root.transform) break;
                    t = t.parent;
                }
            };
            CollectProtectedContent(root, graph,
                config != null && config.conservativeReferenceProtection,
                config == null || config.removeHiddenObjects,
                false,
                retained, live, protect, null, cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();
            var protection = ProtectLivePhysics(root, retained, live, protect, cancellationToken);
            if (protection.Unreadable)
            {
                snapshot.Unreadable = true;
                ReportScanSkipped(report, protection.FailureReason);
                return snapshot;
            }

            foreach (var driver in protection.AliveDrivers)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var component = driver.component;
                if (!component) continue;
                var entry = new PhysicsSettingSnapshot
                {
                    componentId = component.GetInstanceID(),
                    springIndex = driver.springIndex,
                    name = component.name,
                    kind = driver.kind,
                    wasMovable = IsDriverMovable(driver),
                    driver = driver
                };
                if (driver.range != null)
                    foreach (var target in driver.range)
                        if (target) entry.targetIds.Add(target.GetInstanceID());
                foreach (var collider in driver.colliders)
                    if (collider)
                    {
                        int id = collider.GetInstanceID();
                        if (!entry.colliderIds.Contains(id)) entry.colliderIds.Add(id);
                    }
                snapshot.Settings.Add(entry);
            }
            return snapshot;
        }

        internal static void VerifySnapshot(GameObject root, OptimizationReport report,
            PhysicsRetentionSnapshot snapshot, ICollection<int> explainedRemovedIds,
            IReadOnlyDictionary<int, int> colliderReplacements,
            IReadOnlyDictionary<int, int> physBoneReplacements = null,
            ICollection<int> removedTransformIds = null)
        {
            if (!root || report == null || snapshot == null || snapshot.Unreadable) return;
            var context = new PhysicsReadContext();
            var currentDrivers = CollectDrivers(root, context);
            if (context.Unreadable)
            {
                ReportScanSkipped(report, string.Join("; ", context.Problems.Take(3)));
                return;
            }
            EnsureRanges(currentDrivers);
            var currentByKey = new Dictionary<(int, int), PhysicsDriver>();
            foreach (var driver in currentDrivers)
            {
                if (!driver.component) continue;
                var key = (driver.component.GetInstanceID(), driver.springIndex);
                if (!currentByKey.ContainsKey(key)) currentByKey[key] = driver;
            }

            int remaining = 0;
            int explained = 0;
            int targetRemoved = 0;
            int lost = 0;
            int empty = 0;
            int missingColliders = 0;
            string lostPath = "";
            string emptyPath = "";
            string colliderPath = "";

            void CheckColliders(PhysicsSettingSnapshot entry, List<Component> colliders)
            {
                var currentColliders = new HashSet<int>();
                foreach (var collider in colliders)
                    if (collider) currentColliders.Add(collider.GetInstanceID());
                foreach (var originalId in entry.colliderIds)
                {
                    int expectedId = originalId;
                    if (colliderReplacements != null &&
                        colliderReplacements.TryGetValue(originalId, out int replacement))
                        expectedId = replacement;
                    if (currentColliders.Contains(expectedId)) continue;
                    missingColliders++;
                    if (string.IsNullOrEmpty(colliderPath)) colliderPath = entry.name;
                }
            }

            foreach (var entry in snapshot.Settings)
            {
                if (entry == null) continue;
                var key = (entry.componentId, entry.springIndex);
                if (currentByKey.TryGetValue(key, out var current))
                {
                    remaining++;
                    if (entry.wasMovable && !IsDriverMovable(current))
                    {
                        empty++;
                        if (string.IsNullOrEmpty(emptyPath)) emptyPath = entry.name;
                    }
                    CheckColliders(entry, current.colliders);
                    continue;
                }

                if (physBoneReplacements != null && physBoneReplacements.ContainsKey(entry.componentId))
                {
                    int finalId = ResolveReplacement(entry.componentId, physBoneReplacements);
                    if (currentByKey.TryGetValue((finalId, entry.springIndex), out var replacement) ||
                        (entry.springIndex != -1 && currentByKey.TryGetValue((finalId, -1), out replacement)))
                    {
                        explained++;
                        if (entry.wasMovable && !IsDriverMovable(replacement))
                        {
                            empty++;
                            if (string.IsNullOrEmpty(emptyPath)) emptyPath = entry.name;
                        }
                        CheckColliders(entry, replacement.colliders);
                        continue;
                    }
                    if (!entry.wasMovable) continue;
                    lost++;
                    if (string.IsNullOrEmpty(lostPath)) lostPath = entry.name;
                    continue;
                }

                if (explainedRemovedIds != null && explainedRemovedIds.Contains(entry.componentId))
                {
                    explained++;
                    continue;
                }

                if (!entry.wasMovable) continue;

                bool anyTargetRemains = false;
                if (entry.driver != null && entry.driver.range != null)
                {
                    foreach (var target in entry.driver.range)
                    {
                        if (!target) continue;
                        if (target == root.transform || target.IsChildOf(root.transform))
                        {
                            anyTargetRemains = true;
                            break;
                        }
                    }
                }
                if (!anyTargetRemains)
                {
                    bool allTargetsRecorded = entry.targetIds.Count > 0 && removedTransformIds != null &&
                        entry.targetIds.All(id => removedTransformIds.Contains(id));
                    if (allTargetsRecorded)
                    {
                        targetRemoved++;
                        continue;
                    }
                    lost++;
                    if (string.IsNullOrEmpty(lostPath)) lostPath = entry.name;
                    continue;
                }
                lost++;
                if (string.IsNullOrEmpty(lostPath)) lostPath = entry.name;
            }

            if (lost > 0)
            {
                report.Add(OptimizationSeverity.Warning, LostCode, lostPath,
                    $"最適化前に動作していたPhysBoneが説明のないまま {lost} 件減少しました（開始 {snapshot.Settings.Count} 件、残存 {remaining} 件、統合・重複除去 {explained} 件、対象削除 {targetRemoved} 件）。揺れ物が失われていないか最適化後のアバターを確認してください。",
                    lost, snapshot.Settings.Count, remaining, explained, targetRemoved);
            }
            if (empty > 0)
            {
                report.Add(OptimizationSeverity.Warning, EmptyCode, emptyPath,
                    $"最適化前に動作可能だったPhysBone {empty} 件が、子なし・endpoint 0 になりました。",
                    empty);
            }
            if (missingColliders > 0)
            {
                report.Add(OptimizationSeverity.Warning, ColliderLostCode, colliderPath,
                    $"生存しているPhysBoneが参照していたコライダー {missingColliders} 件が失われました。",
                    missingColliders);
            }
        }

        internal static bool TryBuildPhysicsProtectionMap(GameObject root,
            Dictionary<Transform, HashSet<Component>> protectedBy, out string failure)
        {
            failure = null;
            var context = new PhysicsReadContext();
            var drivers = CollectDrivers(root, context);
            if (context.Unreadable)
            {
                failure = string.Join("; ", context.Problems.Take(3));
                return false;
            }
            EnsureRanges(drivers);
            foreach (var driver in drivers)
            {
                if (!driver.component) continue;
                AddProtectedTransform(protectedBy, driver.component.transform, driver.component);
                foreach (var rootTransform in driver.roots)
                    AddProtectedTransform(protectedBy, rootTransform, driver.component);
                if (driver.range != null)
                    foreach (var rangeTransform in driver.range)
                        AddProtectedTransform(protectedBy, rangeTransform, driver.component);
                foreach (var collider in driver.colliders)
                {
                    if (!collider) continue;
                    AddProtectedTransform(protectedBy, collider.transform, driver.component);
                }
                foreach (var colliderRoot in driver.colliderRoots)
                    AddProtectedTransform(protectedBy, colliderRoot, driver.component);
                foreach (var extra in driver.extraRefs)
                    AddProtectedTransform(protectedBy, extra, driver.component);
                foreach (var ignored in driver.ignored)
                    AddProtectedTransform(protectedBy, ignored, driver.component);
            }
            return true;
        }

        private static void AddProtectedTransform(Dictionary<Transform, HashSet<Component>> map,
            Transform transform, Component owner)
        {
            if (!transform || !owner) return;
            if (!map.TryGetValue(transform, out var owners))
            {
                owners = new HashSet<Component>();
                map[transform] = owners;
            }
            owners.Add(owner);
        }

        private static int ResolveReplacement(int id, IReadOnlyDictionary<int, int> map)
        {
            int current = id;
            for (int i = 0; i < 64 && map != null; i++)
            {
                if (!map.TryGetValue(current, out int next) || next == current) break;
                current = next;
            }
            return current;
        }

        internal static bool TryCheckReadable(GameObject root, OptimizationReport report, out string failure)
        {
            failure = null;
            if (!root) return true;
            var context = new PhysicsReadContext();
            CollectDrivers(root, context);
            if (!context.Unreadable) return true;
            failure = string.Join("; ", context.Problems.Take(3));
            ReportScanSkipped(report, failure);
            return false;
        }

        internal static void ReportScanSkipped(OptimizationReport report, string failure)
        {
            if (report == null) return;
            if (report.findings.Exists(f => f != null && f.code == ScanSkippedCode)) return;
            string detail = string.IsNullOrEmpty(failure) ? "" : "（" + failure + "）";
            report.Add(OptimizationSeverity.Warning, ScanSkippedCode, "",
                "物理設定のレイアウトを読み取れなかったため、このコピーでの骨・非表示オブジェクトの削除を見送りました。" + detail,
                failure ?? "");
        }

        private static bool IsDriverMovable(PhysicsDriver driver)
        {
            if (driver == null) return false;
            if (driver.kind == PhysicsDriverKind.PhysBone && driver.endpointNonZero) return true;
            if (driver.kind == PhysicsDriverKind.Vrm10Spring) return driver.roots.Count >= 2;
            if (driver.range == null) return false;
            foreach (var rootTransform in driver.roots)
            {
                if (!rootTransform) continue;
                foreach (var target in driver.range)
                {
                    if (!target || target == rootTransform) continue;
                    if (target.IsChildOf(rootTransform)) return true;
                }
            }
            return false;
        }

        private static void ProtectDriver(PhysicsDriver driver, Action<Transform> protect,
            Action<Transform> markLive)
        {
            if (driver.component)
            {
                var host = driver.component.transform;
                protect(host);
                markLive(host);
            }
            if (driver.range != null)
            {
                foreach (var t in driver.range)
                {
                    if (!t) continue;
                    protect(t);
                    markLive(t);
                }
            }
            foreach (var collider in driver.colliders)
            {
                if (!collider) continue;
                var transform = collider.transform;
                protect(transform);
                markLive(transform);
            }
            foreach (var root in driver.colliderRoots)
            {
                if (!root) continue;
                protect(root);
                markLive(root);
            }
            foreach (var extra in driver.extraRefs)
            {
                if (!extra) continue;
                protect(extra);
                markLive(extra);
            }
        }

        private static List<PhysicsDriver> CollectDrivers(GameObject root, PhysicsReadContext context,
            CancellationToken cancellationToken = default)
        {
            var drivers = new List<PhysicsDriver>();
            if (!root) return drivers;
            var components = root.GetComponentsInChildren<Component>(true);
            for (int index = 0; index < components.Length; index++)
            {
                if ((index & 63) == 0) cancellationToken.ThrowIfCancellationRequested();
                var component = components[index];
                if (!component) continue;
                string name = component.GetType().Name;
                string fullName = component.GetType().FullName ?? "";
                if (name == "VRCPhysBone")
                {
                    ReadPhysBone(component, drivers, context);
                }
                else if (fullName == CorePhysicsConstants.PortableDynamicBoneFullName ||
                         fullName == "nadena.dev.ndmf.multiplatform.components.PortableDynamicBone" ||
                         name == "PortableDynamicBone")
                {
                    ReadPortableDynamicBone(component, drivers, context);
                }
                else if (name == "DynamicBone")
                {
                    ReadDynamicBone(component, drivers, context);
                }
                else if (name == "VRMSpringBone")
                {
                    ReadVrmSpringBone(component, drivers, context);
                }
                else if (fullName == "UniVRM10.Vrm10Instance")
                {
                    ReadUniVrm10Drivers(component, drivers, context);
                }
            }
            return drivers;
        }

        private static void ReadPhysBone(Component component, List<PhysicsDriver> drivers,
            PhysicsReadContext context)
        {
            string label = component.GetType().FullName ?? component.GetType().Name;
            try
            {
                using var so = new SerializedObject(component);
                var driver = new PhysicsDriver { component = component, kind = PhysicsDriverKind.PhysBone };
                if (!TryReadTransform(so, label, context, true, new[] { "rootTransform" }, out var rootTransform))
                    return;
                driver.roots.Add(rootTransform ? rootTransform : component.transform);
                var ignores = new List<Transform>();
                if (!TryReadTransforms(so, label, context, true, "ignoreTransforms", ignores)) return;
                driver.ignored.UnionWith(ignores);
                if (!TryReadComponents(so, label, context, true, "colliders", driver.colliders)) return;
                if (!ReadColliderRoots(driver, context)) return;
                if (!TryReadVector3(so, label, context, true, "endpointPosition", out var endpoint)) return;
                driver.endpointNonZero = endpoint.sqrMagnitude > EndpointToleranceSqr;
                drivers.Add(driver);
            }
            catch (Exception e)
            {
                context.Fail(label + ": " + e.GetType().Name);
            }
        }

        private static void ReadPortableDynamicBone(Component component, List<PhysicsDriver> drivers,
            PhysicsReadContext context)
        {
            string label = component.GetType().FullName ?? component.GetType().Name;
            try
            {
                using var so = new SerializedObject(component);
                var driver = new PhysicsDriver { component = component, kind = PhysicsDriverKind.Portable };
                if (!TryReadTransform(so, label, context, true, new[] { "m_root" }, out var rootTransform))
                    return;
                driver.roots.Add(rootTransform ? rootTransform : component.transform);
                var ignores = new List<Transform>();
                if (!TryReadTransforms(so, label, context, false, "m_ignoreTransforms.m_value", ignores)) return;
                driver.ignored.UnionWith(ignores);
                if (!TryReadComponents(so, label, context, false, "m_colliders.m_value", driver.colliders)) return;
                if (!ReadColliderRoots(driver, context)) return;
                drivers.Add(driver);
            }
            catch (Exception e)
            {
                context.Fail(label + ": " + e.GetType().Name);
            }
        }

        private static void ReadDynamicBone(Component component, List<PhysicsDriver> drivers,
            PhysicsReadContext context)
        {
            string label = component.GetType().FullName ?? component.GetType().Name;
            try
            {
                using var so = new SerializedObject(component);
                var driver = new PhysicsDriver { component = component, kind = PhysicsDriverKind.DynamicBone };
                if (!TryReadTransform(so, label, context, true, DynamicBoneRootNames, out var rootTransform))
                    return;
                driver.roots.Add(rootTransform ? rootTransform : component.transform);
                var ignores = new List<Transform>();
                if (!TryReadTransforms(so, label, context, false, "m_Exclusions", ignores)) return;
                driver.ignored.UnionWith(ignores);
                if (!TryReadComponents(so, label, context, false, "m_Colliders", driver.colliders)) return;
                if (!ReadColliderRoots(driver, context)) return;
                drivers.Add(driver);
            }
            catch (Exception e)
            {
                context.Fail(label + ": " + e.GetType().Name);
            }
        }

        private static void ReadVrmSpringBone(Component component, List<PhysicsDriver> drivers,
            PhysicsReadContext context)
        {
            string label = component.GetType().FullName ?? component.GetType().Name;
            try
            {
                using var so = new SerializedObject(component);
                var roots = new List<Transform>();
                if (!TryReadTransforms(so, label, context, true, "RootBones", roots)) return;
                if (roots.Count == 0) return;
                var driver = new PhysicsDriver { component = component, kind = PhysicsDriverKind.VrmSpringBone };
                driver.roots.AddRange(roots);
                if (!TryReadComponents(so, label, context, false, "ColliderGroups", driver.colliders)) return;
                if (!TryReadTransform(so, label, context, false, new[] { "m_center" }, out var center)) return;
                if (center) driver.extraRefs.Add(center);
                if (!ReadColliderRoots(driver, context)) return;
                drivers.Add(driver);
            }
            catch (Exception e)
            {
                context.Fail(label + ": " + e.GetType().Name);
            }
        }

        private static void ReadUniVrm10Drivers(Component instance, List<PhysicsDriver> drivers,
            PhysicsReadContext context)
        {
            string label = instance.GetType().FullName ?? instance.GetType().Name;
            try
            {
                using var so = new SerializedObject(instance);
                var springBone = so.FindProperty("SpringBone");
                if (springBone == null)
                {
                    context.Fail(label + ".SpringBone is missing.");
                    return;
                }
                var springs = springBone.FindPropertyRelative("Springs") ?? so.FindProperty("SpringBone.Springs");
                if (springs == null || !springs.isArray)
                {
                    context.Fail(label + ".SpringBone.Springs is missing or not an array.");
                    return;
                }
                for (int i = 0; i < springs.arraySize; i++)
                {
                    var spring = springs.GetArrayElementAtIndex(i);
                    if (spring == null)
                    {
                        context.Fail(label + ".SpringBone.Springs[" + i + "] is missing.");
                        continue;
                    }
                    var joints = spring.FindPropertyRelative("Joints");
                    if (joints == null || !joints.isArray)
                    {
                        context.Fail(label + ".SpringBone.Springs[" + i + "].Joints is missing or not an array.");
                        continue;
                    }
                    var driver = new PhysicsDriver
                    {
                        component = instance,
                        kind = PhysicsDriverKind.Vrm10Spring,
                        includeDescendants = false,
                        springIndex = i
                    };
                    for (int j = 0; j < joints.arraySize; j++)
                    {
                        var element = joints.GetArrayElementAtIndex(j);
                        var joint = element.objectReferenceValue as Component;
                        if (joint) driver.roots.Add(joint.transform);
                    }
                    if (driver.roots.Count == 0) continue;

                    var groups = spring.FindPropertyRelative("ColliderGroups");
                    if (groups != null)
                    {
                        if (!groups.isArray)
                        {
                            context.Fail(label + ".SpringBone.Springs[" + i + "].ColliderGroups is not an array.");
                            continue;
                        }
                        for (int g = 0; g < groups.arraySize; g++)
                        {
                            var group = groups.GetArrayElementAtIndex(g).objectReferenceValue as Component;
                            if (!group) continue;
                            driver.colliders.Add(group);
                            try
                            {
                                using var groupSo = new SerializedObject(group);
                                var groupColliders = new List<Component>();
                                if (!TryReadComponents(groupSo, group.GetType().FullName ?? group.GetType().Name,
                                        context, false, "Colliders", groupColliders)) continue;
                                driver.colliders.AddRange(groupColliders);
                            }
                            catch (Exception e)
                            {
                                context.Fail(group.GetType().Name + ": " + e.GetType().Name);
                            }
                        }
                    }
                    var center = spring.FindPropertyRelative("Center");
                    if (center != null)
                    {
                        if (center.propertyType != SerializedPropertyType.ObjectReference)
                        {
                            context.Fail(label + ".SpringBone.Springs[" + i + "].Center is not an object reference.");
                            continue;
                        }
                        if (center.objectReferenceValue is Transform centerTransform && centerTransform)
                            driver.extraRefs.Add(centerTransform);
                    }
                    if (!ReadColliderRoots(driver, context)) continue;
                    drivers.Add(driver);
                }
            }
            catch (Exception e)
            {
                context.Fail(label + ": " + e.GetType().Name);
            }
        }

        private static bool ReadColliderRoots(PhysicsDriver driver, PhysicsReadContext context)
        {
            foreach (var collider in driver.colliders)
            {
                if (!collider) continue;
                string label = collider.GetType().FullName ?? collider.GetType().Name;
                try
                {
                    using var so = new SerializedObject(collider);
                    if (!TryReadTransform(so, label, context, false, ColliderRootNames, out var root)) return false;
                    if (root) driver.colliderRoots.Add(root);
                }
                catch (Exception e)
                {
                    context.Fail(label + ": " + e.GetType().Name);
                    return false;
                }
            }
            return true;
        }

        private static bool TryReadTransform(SerializedObject so, string label, PhysicsReadContext context,
            bool required, string[] names, out Transform value)
        {
            value = null;
            bool found = false;
            foreach (var name in names)
            {
                var property = so.FindProperty(name);
                if (property == null) continue;
                found = true;
                if (property.propertyType != SerializedPropertyType.ObjectReference)
                {
                    context.Fail(label + "." + name + " is not an object reference.");
                    return false;
                }
                var raw = property.objectReferenceValue;
                if (raw == null) continue;
                if (!(raw is Transform transform))
                {
                    context.Fail(label + "." + name + " does not reference a Transform.");
                    return false;
                }
                value = transform;
                return true;
            }
            if (!found && required)
            {
                context.Fail(label + "." + names[0] + " is missing.");
                return false;
            }
            return true;
        }

        private static bool TryReadTransforms(SerializedObject so, string label, PhysicsReadContext context,
            bool required, string path, List<Transform> values)
        {
            var property = so.FindProperty(path);
            if (property == null)
            {
                if (required)
                {
                    context.Fail(label + "." + path + " is missing.");
                    return false;
                }
                return true;
            }
            if (!property.isArray)
            {
                if (property.propertyType == SerializedPropertyType.ObjectReference)
                {
                    var raw = property.objectReferenceValue;
                    if (raw != null && !(raw is Transform))
                    {
                        context.Fail(label + "." + path + " does not reference a Transform.");
                        return false;
                    }
                    if (raw is Transform single && single) values.Add(single);
                    return true;
                }
                context.Fail(label + "." + path + " is not an array.");
                return false;
            }
            for (int i = 0; i < property.arraySize; i++)
            {
                var element = property.GetArrayElementAtIndex(i);
                if (element.propertyType != SerializedPropertyType.ObjectReference)
                {
                    context.Fail(label + "." + path + "[" + i + "] is not an object reference.");
                    return false;
                }
                var raw = element.objectReferenceValue;
                if (raw == null) continue;
                if (!(raw is Transform transform))
                {
                    context.Fail(label + "." + path + "[" + i + "] does not reference a Transform.");
                    return false;
                }
                if (transform) values.Add(transform);
            }
            return true;
        }

        private static bool TryReadComponents(SerializedObject so, string label, PhysicsReadContext context,
            bool required, string path, List<Component> values)
        {
            var property = so.FindProperty(path);
            if (property == null)
            {
                if (required)
                {
                    context.Fail(label + "." + path + " is missing.");
                    return false;
                }
                return true;
            }
            if (!property.isArray)
            {
                if (property.propertyType == SerializedPropertyType.ObjectReference)
                {
                    var raw = property.objectReferenceValue;
                    if (raw != null && !(raw is Component))
                    {
                        context.Fail(label + "." + path + " does not reference a Component.");
                        return false;
                    }
                    if (raw is Component single && single) values.Add(single);
                    return true;
                }
                context.Fail(label + "." + path + " is not an array.");
                return false;
            }
            for (int i = 0; i < property.arraySize; i++)
            {
                var element = property.GetArrayElementAtIndex(i);
                if (element.propertyType != SerializedPropertyType.ObjectReference)
                {
                    context.Fail(label + "." + path + "[" + i + "] is not an object reference.");
                    return false;
                }
                var raw = element.objectReferenceValue;
                if (raw == null) continue;
                if (!(raw is Component component))
                {
                    context.Fail(label + "." + path + "[" + i + "] does not reference a Component.");
                    return false;
                }
                if (component) values.Add(component);
            }
            return true;
        }

        private static bool TryReadVector3(SerializedObject so, string label, PhysicsReadContext context,
            bool required, string path, out Vector3 value)
        {
            value = Vector3.zero;
            var property = so.FindProperty(path);
            if (property == null)
            {
                if (required)
                {
                    context.Fail(label + "." + path + " is missing.");
                    return false;
                }
                return true;
            }
            if (property.propertyType != SerializedPropertyType.Vector3)
            {
                context.Fail(label + "." + path + " is not a Vector3.");
                return false;
            }
            value = property.vector3Value;
            return true;
        }

        private static void EnsureRanges(List<PhysicsDriver> drivers)
        {
            for (int i = 0; i < drivers.Count; i++)
            {
                var driver = drivers[i];
                if (driver.range != null) continue;
                var range = new List<Transform>();
                foreach (var root in driver.roots)
                    CollectRange(root, driver.ignored, driver.includeDescendants, range);
                driver.range = range;
            }
        }

        private static void CollectRange(Transform transform, HashSet<Transform> ignored,
            bool includeDescendants, List<Transform> targets)
        {
            if (!transform) return;
            if (ignored != null && ignored.Contains(transform)) return;
            targets.Add(transform);
            if (!includeDescendants) return;
            for (int i = 0; i < transform.childCount; i++)
                CollectRange(transform.GetChild(i), ignored, true, targets);
        }
    }
}
