using System;
using System.Collections.Generic;
using SHIKI.AvatarOptimization.Safety.Animation;
using UnityEngine;

namespace SHIKI.AvatarOptimization.Safety
{
    public sealed class ProtectionEntry
    {
        public UnityEngine.Object Target { get; }
        public ProtectionScope Scope { get; }
        public ReferenceConfidence Confidence { get; }
        public string Source { get; }
        public string Reason { get; }

        public ProtectionEntry(UnityEngine.Object target, ProtectionScope scope,
            ReferenceConfidence confidence, string source, string reason)
        {
            Target = target;
            Scope = scope;
            Confidence = confidence;
            Source = source ?? "";
            Reason = reason ?? "";
        }
    }

    public sealed class AvatarReferenceGraph
    {
        private readonly Dictionary<(int instanceId, ProtectionScope scope), ProtectionEntry> entries =
            new Dictionary<(int, ProtectionScope), ProtectionEntry>();
        private readonly HashSet<string> animatedBlendShapes = new HashSet<string>(StringComparer.Ordinal);
        private readonly List<UnresolvedReferenceEntry> unresolvedEntries = new List<UnresolvedReferenceEntry>();
        private readonly Dictionary<Renderer, string> dynamicCoverExclusions = new Dictionary<Renderer, string>();
        private DynamicBindingSummary bindingSummary = new DynamicBindingSummary();

        public IReadOnlyCollection<ProtectionEntry> AllProtections => entries.Values;
        public IReadOnlyCollection<string> AnimatedBlendShapes => animatedBlendShapes;
        public IReadOnlyCollection<UnresolvedReferenceEntry> UnresolvedEntries => unresolvedEntries;
        public IReadOnlyDictionary<Renderer, string> DynamicCoverExclusions => dynamicCoverExclusions;

        public void AddProtection(UnityEngine.Object target, ProtectionScope scope,
            ReferenceConfidence confidence, string source, string reason)
        {
            if (!target) return;
            var key = (target.GetInstanceID(), scope);
            if (!entries.ContainsKey(key))
                entries[key] = new ProtectionEntry(target, scope, confidence, source, reason);
        }

        public void MarkProtectedBlendShape(string name)
        {
            if (!string.IsNullOrEmpty(name)) animatedBlendShapes.Add(name);
        }

        public void AddUnresolved(UnresolvedReferenceEntry entry)
        {
            if (entry != null) unresolvedEntries.Add(entry);
        }

        public bool IsProtected(UnityEngine.Object target, ProtectionScope scope) =>
            target && entries.ContainsKey((target.GetInstanceID(), scope));

        public bool TryGetProtection(UnityEngine.Object target, ProtectionScope scope, out ProtectionEntry entry)
        {
            if (target && entries.TryGetValue((target.GetInstanceID(), scope), out entry))
                return true;
            entry = null;
            return false;
        }

        public bool IsBlendShapeAnimated(string blendShapeName) =>
            !string.IsNullOrEmpty(blendShapeName) && animatedBlendShapes.Contains(blendShapeName);

        public bool CanBecomeInactive(Transform target) => target && bindingSummary.CanBecomeInactive(target);
        public bool CanBecomeActive(Transform target) => target && bindingSummary.CanBecomeActive(target);

        public bool IsRendererMaterialAnimated(Renderer renderer) =>
            renderer && bindingSummary.MaterialAnimatedRenderers.Contains(renderer);

        public bool IsRendererUvAnimated(Renderer renderer) =>
            renderer && bindingSummary.UvAnimatedRenderers.Contains(renderer);

        public bool CanBecomeEnabled(Renderer renderer) =>
            renderer && bindingSummary.CanEnableRenderers.Contains(renderer);

        public bool CanBecomeActiveSelf(Transform target) =>
            target && bindingSummary.CanBecomeActiveMap.TryGetValue(target, out bool value) && value;

        public bool CanRendererBeHiddenOrTransparent(Renderer renderer, out string reason)
        {
            if (!renderer) { reason = null; return false; }
            if (bindingSummary.CanBecomeInactive(renderer.transform))
            {
                reason = "Transform or ancestor has m_IsActive animated to 0.";
                return true;
            }
            if (bindingSummary.DynamicHideOrTransparentReasons.TryGetValue(renderer, out reason))
                return true;
            reason = null;
            return false;
        }

        public bool TryGetBlendShapeUsage(Renderer renderer, string blendShapeName, out DynamicBlendShapeUsage usage)
        {
            if (renderer && !string.IsNullOrEmpty(blendShapeName))
                return bindingSummary.BlendShapes.TryGetValue((renderer, blendShapeName), out usage);
            usage = null;
            return false;
        }

        public void RegisterDynamicCoverExclusion(Renderer renderer, string reason)
        {
            if (renderer && !dynamicCoverExclusions.ContainsKey(renderer))
                dynamicCoverExclusions[renderer] = reason ?? "Dynamic outfit";
        }

        public static AvatarReferenceGraph Build(GameObject root, bool conservativeUnknownScan = true)
        {
            var scan = CreateBuild(root, conservativeUnknownScan);
            while (!scan.Step(int.MaxValue, int.MaxValue)) { }
            if (scan.IsCancelled || !scan.IsComplete)
                throw new InvalidOperationException("The avatar reference graph build did not complete.");
            return scan.Graph;
        }

        public static BuildScan CreateBuild(GameObject root, bool conservativeUnknownScan = true)
        {
            if (!root) throw new ArgumentNullException(nameof(root));
            return new BuildScan(root, conservativeUnknownScan);
        }

        public sealed class BuildScan
        {
            private enum Phase
            {
                Start,
                HumanoidBones,
                SkinnedRootBones,
                Physics,
                AnimationSources,
                AnimationClips,
                BindingSummary,
                BindingProtections,
                AnimatedTransforms,
                BlendShapes,
                DynamicCover,
                Components,
                Complete,
                Cancelled
            }

            private readonly GameObject root;
            private readonly bool conservativeUnknownScan;
            private readonly AvatarReferenceGraph graph = new AvatarReferenceGraph();
            private Phase phase = Phase.Start;
            private Animator[] animators;
            private int animatorIndex;
            private int humanBoneIndex;
            private SkinnedMeshRenderer[] skins;
            private int skinIndex;
            private Component[] physicsComponents;
            private int physicsIndex;
            private List<AnimatorSourceEntry> sources;
            private List<CollectedClipEntry> clips;
            private KeyValuePair<Transform, bool>[] activeEntries;
            private int activeIndex;
            private Transform[] animatedTransforms;
            private int animatedIndex;
            private KeyValuePair<(Renderer, string), DynamicBlendShapeUsage>[] blendShapes;
            private int blendShapeIndex;
            private Renderer[] renderers;
            private int rendererIndex;
            private AvatarComponentReferenceScanner.ScanOperation componentScan;

            internal BuildScan(GameObject root, bool conservativeUnknownScan)
            {
                this.root = root;
                this.conservativeUnknownScan = conservativeUnknownScan;
            }

            public AvatarReferenceGraph Graph => graph;
            public bool IsComplete => phase == Phase.Complete;
            public bool IsCancelled => phase == Phase.Cancelled;

            public float Progress
            {
                get
                {
                    switch (phase)
                    {
                        case Phase.Start: return 0f;
                        case Phase.HumanoidBones: return 0.08f;
                        case Phase.SkinnedRootBones: return 0.16f;
                        case Phase.Physics: return 0.28f;
                        case Phase.AnimationSources: return 0.40f;
                        case Phase.AnimationClips: return 0.52f;
                        case Phase.BindingSummary: return 0.64f;
                        case Phase.BindingProtections: return 0.70f;
                        case Phase.AnimatedTransforms: return 0.75f;
                        case Phase.BlendShapes: return 0.79f;
                        case Phase.DynamicCover: return 0.82f;
                        case Phase.Components:
                            return 0.85f + 0.15f * (componentScan != null ? componentScan.Progress : 0f);
                        case Phase.Complete: return 1f;
                        default: return 0f;
                    }
                }
            }

            public void Cancel()
            {
                if (IsComplete || IsCancelled) return;
                phase = Phase.Cancelled;
                animators = null;
                skins = null;
                physicsComponents = null;
                sources = null;
                clips = null;
                activeEntries = null;
                animatedTransforms = null;
                blendShapes = null;
                renderers = null;
                componentScan?.Cancel();
                componentScan = null;
            }

            public bool Step(int transformBudget = 128, int componentBudget = 32)
            {
                if (IsComplete || IsCancelled) return true;
                if (!root)
                {
                    Cancel();
                    return true;
                }

                int transformQuota = Math.Max(1, transformBudget);
                int componentQuota = Math.Max(1, componentBudget);

                switch (phase)
                {
                    case Phase.Start:
                        graph.AddProtection(root.transform, ProtectionScope.BoneTransform,
                            ReferenceConfidence.Exact, "AvatarRoot",
                            "Avatar root transform is always protected.");
                        animators = root.GetComponentsInChildren<Animator>(true);
                        phase = Phase.HumanoidBones;
                        return false;
                    case Phase.HumanoidBones:
                        if (!StepHumanoidBones(transformQuota)) return false;
                        skins = root.GetComponentsInChildren<SkinnedMeshRenderer>(true);
                        phase = Phase.SkinnedRootBones;
                        return false;
                    case Phase.SkinnedRootBones:
                        while (skinIndex < skins.Length)
                        {
                            if (transformQuota <= 0) return false;
                            var skin = skins[skinIndex++];
                            transformQuota--;
                            if (skin && skin.rootBone)
                                graph.AddProtection(skin.rootBone, ProtectionScope.BoneTransform,
                                    ReferenceConfidence.Exact, $"SkinnedMeshRenderer:{skin.name}",
                                    "Referenced as SkinnedMeshRenderer.rootBone.");
                        }
                        physicsComponents = root.GetComponentsInChildren<Component>(true);
                        phase = Phase.Physics;
                        return false;
                    case Phase.Physics:
                        while (physicsIndex < physicsComponents.Length)
                        {
                            if (componentQuota <= 0) return false;
                            var component = physicsComponents[physicsIndex++];
                            componentQuota--;
                            if (!component) continue;
                            string typeName = component.GetType().Name;
                            if (typeName == CorePhysicsConstants.VrcPhysBoneSimpleName ||
                                component.GetType().FullName == CorePhysicsConstants.PortableDynamicBoneFullName ||
                                typeName.IndexOf("SpringBone", StringComparison.OrdinalIgnoreCase) >= 0)
                            {
                                graph.AddProtection(component.transform, ProtectionScope.PhysBone,
                                    ReferenceConfidence.Exact, typeName, "Physics root.");
                                foreach (var child in component.GetComponentsInChildren<Transform>(true))
                                    if (child)
                                        graph.AddProtection(child, ProtectionScope.BoneTransform,
                                            ReferenceConfidence.Exact, typeName, "Physics chain.");
                            }
                        }
                        phase = Phase.AnimationSources;
                        return false;
                    case Phase.AnimationSources:
                        sources = AnimatorSourceCollector.Collect(root);
                        clips = new List<CollectedClipEntry>();
                        phase = Phase.AnimationClips;
                        return false;
                    case Phase.AnimationClips:
                        AnimatorGraphWalker.WalkAll(sources, clips, graph.unresolvedEntries);
                        phase = Phase.BindingSummary;
                        return false;
                    case Phase.BindingSummary:
                        graph.bindingSummary = DynamicBindingAnalyzer.Analyze(root, clips);
                        activeEntries = new List<KeyValuePair<Transform, bool>>(
                            graph.bindingSummary.CanBecomeActiveMap).ToArray();
                        animatedTransforms = new List<Transform>(
                            graph.bindingSummary.AnimatedTransforms).ToArray();
                        blendShapes = new List<KeyValuePair<(Renderer, string), DynamicBlendShapeUsage>>(
                            graph.bindingSummary.BlendShapes).ToArray();
                        renderers = root.GetComponentsInChildren<Renderer>(true);
                        phase = Phase.BindingProtections;
                        return false;
                    case Phase.BindingProtections:
                        while (activeIndex < activeEntries.Length)
                        {
                            if (transformQuota <= 0) return false;
                            var entry = activeEntries[activeIndex++];
                            transformQuota--;
                            if (entry.Value && entry.Key)
                                graph.AddProtection(entry.Key.gameObject, ProtectionScope.GameObjectActive,
                                    ReferenceConfidence.Conservative, "Animator",
                                    "GameObject m_IsActive animated to active.");
                        }
                        phase = Phase.AnimatedTransforms;
                        return false;
                    case Phase.AnimatedTransforms:
                        while (animatedIndex < animatedTransforms.Length)
                        {
                            if (transformQuota <= 0) return false;
                            var transform = animatedTransforms[animatedIndex++];
                            transformQuota--;
                            if (transform)
                                graph.AddProtection(transform, ProtectionScope.BoneTransform,
                                    ReferenceConfidence.Exact, "Animator", "Transform animated.");
                        }
                        phase = Phase.BlendShapes;
                        return false;
                    case Phase.BlendShapes:
                        while (blendShapeIndex < blendShapes.Length)
                        {
                            if (transformQuota <= 0) return false;
                            var entry = blendShapes[blendShapeIndex++];
                            transformQuota--;
                            graph.MarkProtectedBlendShape(entry.Key.Item2);
                        }
                        phase = Phase.DynamicCover;
                        return false;
                    case Phase.DynamicCover:
                        while (rendererIndex < renderers.Length)
                        {
                            if (transformQuota <= 0) return false;
                            var renderer = renderers[rendererIndex++];
                            transformQuota--;
                            if (renderer && graph.CanRendererBeHiddenOrTransparent(renderer, out string reason))
                                graph.RegisterDynamicCoverExclusion(renderer, reason);
                        }
                        componentScan = AvatarComponentReferenceScanner.CreateScan(root, graph,
                            conservativeUnknownScan);
                        phase = Phase.Components;
                        return false;
                    case Phase.Components:
                        if (!componentScan.Step(componentQuota)) return false;
                        if (componentScan.IsCancelled)
                        {
                            Cancel();
                            return true;
                        }
                        phase = Phase.Complete;
                        return true;
                    default:
                        return true;
                }
            }

            private bool StepHumanoidBones(int quota)
            {
                while (animatorIndex < animators.Length)
                {
                    var animator = animators[animatorIndex];
                    if (!animator || !animator.isHuman)
                    {
                        animatorIndex++;
                        humanBoneIndex = 0;
                        continue;
                    }
                    while (humanBoneIndex < (int)HumanBodyBones.LastBone)
                    {
                        if (quota <= 0) return false;
                        int boneIndex = humanBoneIndex++;
                        quota--;
                        Transform bone = null;
                        try { bone = animator.GetBoneTransform((HumanBodyBones)boneIndex); } catch { }
                        if (bone)
                            graph.AddProtection(bone, ProtectionScope.BoneTransform,
                                ReferenceConfidence.Exact, $"Humanoid:{(HumanBodyBones)boneIndex}",
                                "Humanoid Avatar bone.");
                    }
                    animatorIndex++;
                    humanBoneIndex = 0;
                }
                return true;
            }
        }
    }
}
