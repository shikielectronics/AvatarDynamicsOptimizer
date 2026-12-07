using System;
using System.Collections.Generic;
using UnityEngine;

namespace SHIKI.AvatarOptimization.UI
{
    /// <summary>Which skeleton the bone overlay shows.</summary>
    public enum AvatarPreviewBoneView
    {
        /// <summary>The source skeleton coloured by the merge plan.</summary>
        Before,
        /// <summary>The skeleton after merging: merged bones gone and survivors re-parented.</summary>
        After
    }

    /// <summary>Settings that decide which protections are still active in the preview.</summary>
    internal readonly struct AvatarPreviewBoneSettings
    {
        internal AvatarPreviewBoneSettings(bool allowUnsafeBodyBoneMerge)
        {
            AllowUnsafeBodyBoneMerge = allowUnsafeBodyBoneMerge;
        }

        /// <summary>Body/Face primary-weight protection is lifted when this is on.</summary>
        internal bool AllowUnsafeBodyBoneMerge { get; }

        internal static AvatarPreviewBoneSettings FromConfig(OptimizationConfig config) =>
            new AvatarPreviewBoneSettings(config != null && config.allowUnsafeBodyBoneMerge);
    }

    /// <summary>
    /// Shared bone-preview classification and topology. Both Avatar Transmute and Avatar Dynamics
    /// Optimizer build their overlay from this so the two previews cannot drift apart.
    /// </summary>
    internal static class AvatarPreviewBoneModel
    {
        // Decisions that no option on the bone page can turn off. Humanoid and renderer-root
        // bones are structural, and the remaining keys are safety fallbacks (unreadable skins,
        // unsupported weight counts, reference scans) that are always protected.
        //
        // Body/Face protection is recorded as "body-renderer" and is NOT in this set: the unsafe
        // Body/Face unlock (allowUnsafeBodyBoneMerge) lifts it, so classification follows that
        // setting instead of hiding it unconditionally.
        private static readonly HashSet<string> AlwaysKeptDecisionKeys =
            new HashSet<string>(StringComparer.Ordinal)
            {
                "avatar-root",
                "humanoid-bone",
                "renderer-root-bone",
                "constraint-driven-target",
                "unreadable-skin",
                "duplicate-palette-transform",
                "more-than-four-weights",
                "animation-scan-failed",
                "component-reference",
                "component-reference-scan-failed"
            };

        internal static bool IsAlwaysKept(BoneMergePreviewEntry entry,
            AvatarPreviewBoneSettings settings)
        {
            if (entry == null || entry.state == BoneMergePreviewState.Merge) return false;
            return IsAlwaysKeptDecisionKey(entry.decisionKey, settings);
        }

        internal static bool IsAlwaysKeptDecisionKey(string decisionKey,
            AvatarPreviewBoneSettings settings)
        {
            if (string.IsNullOrEmpty(decisionKey)) return false;
            if (string.Equals(decisionKey, "body-renderer", StringComparison.Ordinal))
                return !settings.AllowUnsafeBodyBoneMerge;
            return AlwaysKeptDecisionKeys.Contains(decisionKey);
        }

        internal static AvatarPreviewBoneNode[] BuildNodes(BoneMergePreview plan,
            AvatarPreviewBoneView view, bool showAlwaysKeptBones, AvatarPreviewBoneSettings settings,
            out Transform[] transforms)
        {
            transforms = Array.Empty<Transform>();
            if (plan?.skeleton == null || plan.skeleton.Count == 0)
                return Array.Empty<AvatarPreviewBoneNode>();

            var entries = new BoneMergePreviewEntry[plan.skeleton.Count];
            for (int i = 0; i < entries.Length; i++) entries[i] = plan.skeleton[i];
            var indices = new Dictionary<Transform, int>(entries.Length);
            for (int i = 0; i < entries.Length; i++)
            {
                var bone = entries[i]?.bone;
                if (bone && !indices.ContainsKey(bone)) indices[bone] = i;
            }

            var visible = new bool[entries.Length];
            int visibleCount = 0;
            for (int i = 0; i < entries.Length; i++)
            {
                var entry = entries[i];
                bool hidden = view == AvatarPreviewBoneView.After &&
                              entry?.state == BoneMergePreviewState.Merge;
                if (!hidden && !showAlwaysKeptBones && IsAlwaysKept(entry, settings)) hidden = true;
                visible[i] = !hidden;
                if (visible[i]) visibleCount++;
            }
            if (visibleCount == 0) return Array.Empty<AvatarPreviewBoneNode>();

            var compact = new Dictionary<int, int>(visibleCount);
            var transformsList = new List<Transform>(visibleCount);
            var order = new List<int>(visibleCount);
            for (int i = 0; i < entries.Length; i++)
            {
                if (!visible[i]) continue;
                compact[i] = transformsList.Count;
                transformsList.Add(entries[i]?.bone);
                order.Add(i);
            }

            var nodes = new AvatarPreviewBoneNode[visibleCount];
            for (int n = 0; n < order.Count; n++)
            {
                int index = order[n];
                var entry = entries[index];
                int parent = VisibleParent(entries, indices, visible, index);
                int target = -1;
                if (view == AvatarPreviewBoneView.Before && entry?.mergeTarget &&
                    indices.TryGetValue(entry.mergeTarget, out var targetIndex) &&
                    visible[targetIndex])
                    target = compact[targetIndex];
                nodes[n] = new AvatarPreviewBoneNode
                {
                    ParentIndex = parent >= 0 ? compact[parent] : -1,
                    MergeTargetIndex = target,
                    Color = StateColor(entry?.state),
                    EntryIndex = index
                };
            }
            transforms = transformsList.ToArray();
            return nodes;
        }

        private static int VisibleParent(BoneMergePreviewEntry[] entries,
            Dictionary<Transform, int> indices, bool[] visible, int index)
        {
            int parent = ParentIndex(entries, indices, index);
            while (parent >= 0 && !visible[parent]) parent = ParentIndex(entries, indices, parent);
            return parent;
        }

        private static int ParentIndex(BoneMergePreviewEntry[] entries,
            Dictionary<Transform, int> indices, int index)
        {
            var bone = entries[index]?.bone;
            var parent = bone ? bone.parent : null;
            return parent && indices.TryGetValue(parent, out var parentIndex) ? parentIndex : -1;
        }

        private static AvatarPreviewBoneColor StateColor(BoneMergePreviewState? state) =>
            state == BoneMergePreviewState.Merge ? AvatarPreviewBoneColor.Merge :
            state == BoneMergePreviewState.Protected ? AvatarPreviewBoneColor.Protected :
            AvatarPreviewBoneColor.Kept;

        /// <summary>Maps every surviving merge target to the bones folded into it.</summary>
        internal static Dictionary<Transform, List<Transform>> BuildFoldedTargets(BoneMergePreview plan)
        {
            var result = new Dictionary<Transform, List<Transform>>();
            if (plan?.skeleton == null) return result;
            for (int i = 0; i < plan.skeleton.Count; i++)
            {
                var entry = plan.skeleton[i];
                if (entry?.state != BoneMergePreviewState.Merge || !entry.bone || !entry.mergeTarget)
                    continue;
                if (!result.TryGetValue(entry.mergeTarget, out var bones))
                    result[entry.mergeTarget] = bones = new List<Transform>();
                bones.Add(entry.bone);
            }
            return result;
        }

        /// <summary>The core's post-merge skin bone count shown by the after view.</summary>
        internal static int AfterBoneCount(BoneMergePreview plan) => plan?.estimatedBones ?? 0;
    }
}
