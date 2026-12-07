using System.Collections.Generic;
using UnityEditor.Animations;
using UnityEngine;

namespace SHIKI.AvatarOptimization.Safety.Animation
{
    public sealed class CollectedClipEntry
    {
        public AnimationClip Clip { get; }
        public string OriginPath { get; }
        public bool FromOverride { get; }

        public CollectedClipEntry(AnimationClip clip, string originPath, bool fromOverride)
        {
            Clip = clip;
            OriginPath = originPath ?? "";
            FromOverride = fromOverride;
        }
    }

    public sealed class UnresolvedReferenceEntry
    {
        public string Source { get; }
        public string Reason { get; }
        public UnityEngine.Object Context { get; }

        public UnresolvedReferenceEntry(string source, string reason, UnityEngine.Object context = null)
        {
            Source = source ?? "";
            Reason = reason ?? "";
            Context = context;
        }
    }

    public static class AnimatorGraphWalker
    {
        private const int MaxOverrideDepth = 64;

        public static void WalkAll(IEnumerable<AnimatorSourceEntry> sources,
            List<CollectedClipEntry> clips, List<UnresolvedReferenceEntry> unresolved)
        {
            if (sources == null) return;
            var seenClips = new HashSet<AnimationClip>();

            foreach (var src in sources)
            {
                if (src == null) continue;
                if (src.DirectClip)
                {
                    if (seenClips.Add(src.DirectClip))
                        clips.Add(new CollectedClipEntry(src.DirectClip, src.OriginLabel, false));
                    continue;
                }
                if (!src.Controller) continue;

                var overrideMap = new Dictionary<AnimationClip, AnimationClip>();
                bool fromOverride = false;
                var current = src.Controller;
                var visitedOverrides = new HashSet<RuntimeAnimatorController>();
                int depth = 0;

                while (current is AnimatorOverrideController over && depth++ < MaxOverrideDepth && visitedOverrides.Add(over))
                {
                    fromOverride = true;
                    var pairs = new List<KeyValuePair<AnimationClip, AnimationClip>>();
                    over.GetOverrides(pairs);
                    foreach (var p in pairs)
                    {
                        if (p.Key && p.Value && !overrideMap.ContainsKey(p.Key))
                            overrideMap[p.Key] = p.Value;
                    }
                    current = over.runtimeAnimatorController;
                }

                if (current is AnimatorController ac)
                {
                    WalkController(ac, src.OriginLabel, overrideMap, fromOverride, seenClips, clips, unresolved);
                }
                else if (current != null)
                {
                    unresolved.Add(new UnresolvedReferenceEntry(src.OriginLabel,
                        $"Unsupported RuntimeAnimatorController type: {current.GetType().Name}", current));
                }
            }
        }

        private static void WalkController(AnimatorController controller, string origin,
            Dictionary<AnimationClip, AnimationClip> overrideMap, bool fromOverride,
            HashSet<AnimationClip> seenClips, List<CollectedClipEntry> clips, List<UnresolvedReferenceEntry> unresolved)
        {
            if (!controller || controller.layers == null) return;
            var visitedMachines = new HashSet<AnimatorStateMachine>();
            var visitedMotions = new HashSet<Motion>();

            foreach (var layer in controller.layers)
            {
                if (layer == null || !layer.stateMachine) continue;
                WalkStateMachine(layer.stateMachine, $"{origin}/{layer.name}", overrideMap, fromOverride,
                    visitedMachines, visitedMotions, seenClips, clips, unresolved);
            }
        }

        private static void WalkStateMachine(AnimatorStateMachine machine, string path,
            Dictionary<AnimationClip, AnimationClip> overrideMap, bool fromOverride,
            HashSet<AnimatorStateMachine> visitedMachines, HashSet<Motion> visitedMotions,
            HashSet<AnimationClip> seenClips, List<CollectedClipEntry> clips, List<UnresolvedReferenceEntry> unresolved)
        {
            if (!machine || !visitedMachines.Add(machine)) return;

            foreach (var childState in machine.states)
            {
                var state = childState.state;
                if (!state) continue;
                string statePath = $"{path}/{state.name}";
                if (state.motion)
                    WalkMotion(state.motion, statePath, overrideMap, fromOverride, visitedMotions, seenClips, clips, unresolved);
            }

            foreach (var sub in machine.stateMachines)
            {
                if (sub.stateMachine)
                    WalkStateMachine(sub.stateMachine, $"{path}/{sub.stateMachine.name}", overrideMap, fromOverride,
                        visitedMachines, visitedMotions, seenClips, clips, unresolved);
            }
        }

        private static void WalkMotion(Motion motion, string path,
            Dictionary<AnimationClip, AnimationClip> overrideMap, bool fromOverride,
            HashSet<Motion> visitedMotions, HashSet<AnimationClip> seenClips,
            List<CollectedClipEntry> clips, List<UnresolvedReferenceEntry> unresolved)
        {
            if (!motion || !visitedMotions.Add(motion)) return;

            if (motion is AnimationClip clip)
            {
                var resolved = overrideMap.TryGetValue(clip, out var overClip) && overClip ? overClip : clip;
                if (seenClips.Add(resolved))
                    clips.Add(new CollectedClipEntry(resolved, path, fromOverride && resolved != clip));
            }
            else if (motion is BlendTree tree)
            {
                var children = tree.children;
                if (children != null)
                {
                    for (int i = 0; i < children.Length; i++)
                    {
                        if (children[i].motion)
                            WalkMotion(children[i].motion, $"{path}/{tree.name}", overrideMap, fromOverride,
                                visitedMotions, seenClips, clips, unresolved);
                    }
                }
            }
            else
            {
                unresolved.Add(new UnresolvedReferenceEntry(path, $"Unknown Motion type: {motion.GetType().Name}", motion));
            }
        }
    }
}
