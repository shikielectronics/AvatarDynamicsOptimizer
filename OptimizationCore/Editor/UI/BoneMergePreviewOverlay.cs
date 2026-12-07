using System;
using System.Collections.Generic;
using UnityEditor;
using UnityEngine;

namespace SHIKI.AvatarOptimization.UI
{
    internal enum AvatarPreviewBoneColor
    {
        Kept,
        Merge,
        Protected
    }

    internal struct AvatarPreviewBoneNode
    {
        internal int ParentIndex;
        internal int MergeTargetIndex;
        internal AvatarPreviewBoneColor Color;
        internal int EntryIndex;
    }

    internal struct AvatarPreviewBoneSegment
    {
        internal int FromIndex;
        internal int ToIndex;
        internal AvatarPreviewBoneColor Color;
        internal bool IsMergeArrow;
    }

    internal static class AvatarPreviewBoneOverlayLogic
    {
        internal static AvatarPreviewBoneNode[] BuildNodes(BoneMergePreview plan, out Transform[] transforms) =>
            AvatarPreviewBoneModel.BuildNodes(plan, AvatarPreviewBoneView.Before, true, default,
                out transforms);

        internal static AvatarPreviewBoneSegment[] BuildSegments(IReadOnlyList<AvatarPreviewBoneNode> nodes)
        {
            if (nodes == null || nodes.Count == 0) return Array.Empty<AvatarPreviewBoneSegment>();
            var segments = new List<AvatarPreviewBoneSegment>(nodes.Count * 2);
            for (int i = 0; i < nodes.Count; i++)
            {
                var node = nodes[i];
                if (node.ParentIndex >= 0 && node.ParentIndex < nodes.Count)
                    segments.Add(new AvatarPreviewBoneSegment
                    {
                        FromIndex = node.ParentIndex,
                        ToIndex = i,
                        Color = node.Color,
                        IsMergeArrow = false
                    });
                if (node.MergeTargetIndex >= 0 && node.MergeTargetIndex < nodes.Count)
                    segments.Add(new AvatarPreviewBoneSegment
                    {
                        FromIndex = i,
                        ToIndex = node.MergeTargetIndex,
                        Color = AvatarPreviewBoneColor.Merge,
                        IsMergeArrow = true
                    });
            }
            return segments.ToArray();
        }
    }

    /// <summary>
    /// Bone merge overlay: coloured skeleton lines, merge arrows, hover/click picking with the
    /// decision reason. Ported from the Avatar Transmute optimization preview and fed only by the
    /// core <see cref="BoneMergePreview"/> analysis.
    /// </summary>
    internal sealed class BoneMergePreviewOverlay : IDisposable
    {
        private readonly AvatarPreviewView view;
        private readonly AvatarPreviewStrings strings;
        private readonly Vector3[] lineScratch = new Vector3[2];
        private BoneMergePreview plan;
        private BoneMergePreviewEntry[] boneEntries = Array.Empty<BoneMergePreviewEntry>();
        private AvatarPreviewBoneNode[] boneNodes = Array.Empty<AvatarPreviewBoneNode>();
        private Dictionary<Transform, List<Transform>> foldedByTarget =
            new Dictionary<Transform, List<Transform>>();
        private Transform[] boneTransforms = Array.Empty<Transform>();
        private AvatarPreviewBoneSegment[] boneSegments = Array.Empty<AvatarPreviewBoneSegment>();
        private Vector2[] projectedBones = Array.Empty<Vector2>();
        private bool[] projectedBoneVisible = Array.Empty<bool>();
        private AvatarPreviewBoneView boneView = AvatarPreviewBoneView.Before;
        private bool showAlwaysKeptBones;
        private AvatarPreviewBoneSettings settings;
        private int hovered = -1;
        private int pinned = -1;

        internal BoneMergePreviewOverlay(AvatarPreviewView view, AvatarPreviewStrings strings)
        {
            this.view = view;
            this.strings = strings ?? new AvatarPreviewStrings();
        }

        internal int Hovered => hovered;
        internal int Pinned => pinned;
        internal bool HasPlan => boneTransforms.Length > 0;
        internal AvatarPreviewBoneView View => boneView;
        internal bool ShowAlwaysKeptBones => showAlwaysKeptBones;
        internal int NodeCount => boneNodes.Length;

        internal bool HasAlwaysKeptBones
        {
            get
            {
                for (int i = 0; i < boneEntries.Length; i++)
                    if (AvatarPreviewBoneModel.IsAlwaysKept(boneEntries[i], settings)) return true;
                return false;
            }
        }

        internal void SetPlan(BoneMergePreview plan, AvatarPreviewBoneSettings settings)
        {
            if (plan == null) throw new InvalidOperationException("Bone preview returned no plan.");
            this.plan = plan;
            this.settings = settings;
            boneEntries = new BoneMergePreviewEntry[plan.skeleton.Count];
            for (int i = 0; i < boneEntries.Length; i++) boneEntries[i] = plan.skeleton[i];
            foldedByTarget = AvatarPreviewBoneModel.BuildFoldedTargets(plan);
            Rebuild();
        }

        internal void SetView(AvatarPreviewBoneView value)
        {
            if (boneView == value) return;
            boneView = value;
            Rebuild();
        }

        internal void SetShowAlwaysKeptBones(bool value)
        {
            if (showAlwaysKeptBones == value) return;
            showAlwaysKeptBones = value;
            Rebuild();
        }

        private void Rebuild()
        {
            boneNodes = AvatarPreviewBoneModel.BuildNodes(plan, boneView, showAlwaysKeptBones, settings,
                out boneTransforms);
            boneSegments = AvatarPreviewBoneOverlayLogic.BuildSegments(boneNodes);
            FilterSegments();
            projectedBones = new Vector2[boneTransforms.Length];
            projectedBoneVisible = new bool[boneTransforms.Length];
            hovered = pinned = -1;
            UpdateDetails();
        }

        internal void Clear()
        {
            plan = null;
            boneEntries = Array.Empty<BoneMergePreviewEntry>();
            boneNodes = Array.Empty<AvatarPreviewBoneNode>();
            foldedByTarget = new Dictionary<Transform, List<Transform>>();
            boneTransforms = Array.Empty<Transform>();
            boneSegments = Array.Empty<AvatarPreviewBoneSegment>();
            projectedBones = Array.Empty<Vector2>();
            projectedBoneVisible = Array.Empty<bool>();
            hovered = pinned = -1;
            view.SetBoneDetailsText(string.Empty);
        }

        private void FilterSegments()
        {
            float avatarHeight = Mathf.Max(view.AvatarHeight, 0.01f);
            float minimumLength = Mathf.Max(0.001f, avatarHeight * 0.001f);
            float maximumLength = avatarHeight * 0.6f;
            var filtered = new List<AvatarPreviewBoneSegment>(boneSegments.Length);
            for (int i = 0; i < boneSegments.Length; i++)
            {
                var segment = boneSegments[i];
                if (segment.FromIndex < 0 || segment.FromIndex >= boneTransforms.Length ||
                    segment.ToIndex < 0 || segment.ToIndex >= boneTransforms.Length) continue;
                var from = boneTransforms[segment.FromIndex];
                var to = boneTransforms[segment.ToIndex];
                if (!from || !to) continue;
                float length = Vector3.Distance(from.position, to.position);
                if (length < minimumLength || length > maximumLength) continue;
                filtered.Add(segment);
            }
            boneSegments = filtered.ToArray();
        }

        internal void Draw(Rect rect, Camera camera)
        {
            if (boneTransforms.Length == 0 || camera == null) return;
            if (projectedBones.Length != boneTransforms.Length)
            {
                projectedBones = new Vector2[boneTransforms.Length];
                projectedBoneVisible = new bool[boneTransforms.Length];
            }
            float pixelWidth = Mathf.Max(1f, camera.pixelWidth);
            float pixelHeight = Mathf.Max(1f, camera.pixelHeight);
            for (int i = 0; i < boneTransforms.Length; i++)
            {
                var bone = boneTransforms[i];
                if (!bone)
                {
                    projectedBoneVisible[i] = false;
                    continue;
                }
                var screen = camera.WorldToScreenPoint(bone.position);
                projectedBoneVisible[i] = screen.z > 0f;
                projectedBones[i] = new Vector2(rect.x + screen.x / pixelWidth * rect.width,
                    rect.y + rect.height - screen.y / pixelHeight * rect.height);
            }

            Handles.BeginGUI();
            for (int i = 0; i < boneSegments.Length; i++)
            {
                var segment = boneSegments[i];
                if (!projectedBoneVisible[segment.FromIndex] || !projectedBoneVisible[segment.ToIndex]) continue;
                Vector2 from = projectedBones[segment.FromIndex];
                Vector2 to = projectedBones[segment.ToIndex];
                Handles.color = BoneColor(segment.Color);
                lineScratch[0] = new Vector3(from.x, from.y, 0f);
                lineScratch[1] = new Vector3(to.x, to.y, 0f);
                Handles.DrawAAPolyLine(1.5f, lineScratch);
                if (segment.IsMergeArrow) DrawArrowHead(from, to);
            }
            for (int i = 0; i < projectedBones.Length; i++)
            {
                if (!projectedBoneVisible[i]) continue;
                var point = projectedBones[i];
                Handles.color = BoneColor(boneNodes[i].Color);
                Handles.DrawSolidDisc(new Vector3(point.x, point.y, 0f), Vector3.forward,
                    i == hovered || i == pinned ? 3.5f : 2.5f);
            }
            Handles.EndGUI();

            if (hovered >= 0 && pinned < 0 && hovered < projectedBones.Length)
            {
                var point = projectedBones[hovered];
                var labelRect = new Rect(Mathf.Clamp(point.x + 10f, rect.x, rect.xMax - 160f),
                    Mathf.Clamp(point.y - 24f, rect.y, rect.yMax - 42f), 154f, 38f);
                GUI.Label(labelRect, view.BoneDetailsText, EditorStyles.helpBox);
            }
        }

        private void DrawArrowHead(Vector2 from, Vector2 to)
        {
            var direction = (to - from).normalized;
            if (direction.sqrMagnitude < 0.001f) return;
            var perpendicular = new Vector2(-direction.y, direction.x);
            var tip = to - direction * 3f;
            var left = tip - direction * 7f + perpendicular * 4f;
            var right = tip - direction * 7f - perpendicular * 4f;
            lineScratch[0] = new Vector3(tip.x, tip.y, 0f);
            lineScratch[1] = new Vector3(left.x, left.y, 0f);
            Handles.DrawAAPolyLine(1.5f, lineScratch);
            lineScratch[1] = new Vector3(right.x, right.y, 0f);
            Handles.DrawAAPolyLine(1.5f, lineScratch);
        }

        internal bool TryPick(Vector2 point, out int index)
        {
            index = -1;
            float best = 9f * 9f;
            for (int i = 0; i < projectedBones.Length; i++)
            {
                if (!projectedBoneVisible[i]) continue;
                float squared = (projectedBones[i] - point).sqrMagnitude;
                if (squared < best) { best = squared; index = i; }
            }
            for (int i = 0; i < boneSegments.Length; i++)
            {
                var segment = boneSegments[i];
                if (!projectedBoneVisible[segment.FromIndex] || !projectedBoneVisible[segment.ToIndex]) continue;
                float squared = DistanceToSegmentSquared(point, projectedBones[segment.FromIndex],
                    projectedBones[segment.ToIndex]);
                if (squared < best) { best = squared; index = segment.ToIndex; }
            }
            return index >= 0;
        }

        private static float DistanceToSegmentSquared(Vector2 point, Vector2 start, Vector2 end)
        {
            var delta = end - start;
            float lengthSquared = delta.sqrMagnitude;
            if (lengthSquared <= 0.0001f) return (point - start).sqrMagnitude;
            float t = Mathf.Clamp01(Vector2.Dot(point - start, delta) / lengthSquared);
            return (point - (start + delta * t)).sqrMagnitude;
        }

        internal void SetHovered(int index)
        {
            hovered = index;
            UpdateDetails();
        }

        internal void SetPinned(int index)
        {
            pinned = index;
            UpdateDetails();
        }

        internal void ClearPinned() => SetPinned(-1);

        internal void UpdateDetails()
        {
            int index = pinned >= 0 ? pinned : hovered;
            if (index < 0 || index >= boneNodes.Length)
            {
                view.SetBoneDetailsText(strings.BoneHint);
                return;
            }
            int entryIndex = boneNodes[index].EntryIndex;
            if (entryIndex < 0 || entryIndex >= boneEntries.Length || boneEntries[entryIndex]?.bone == null)
            {
                view.SetBoneDetailsText(strings.BoneHint);
                return;
            }
            view.SetBoneDetailsText(Reason(entryIndex));
        }

        private string Reason(int entryIndex)
        {
            var entry = boneEntries[entryIndex];
            if (boneView == AvatarPreviewBoneView.After && entry.bone &&
                foldedByTarget.TryGetValue(entry.bone, out var folded) && folded.Count > 0)
                return strings.BoneFoldedReason(entry.bone.name, SummarizeBones(folded));
            if (entry.state == BoneMergePreviewState.Merge)
                return strings.BoneMergeReason(entry.bone.name,
                    entry.mergeTarget ? entry.mergeTarget.name : strings.BoneUnknown);
            if (entry.state == BoneMergePreviewState.Protected)
                return strings.BoneProtectedReason(entry.bone.name);
            return strings.BoneKeptReason(entry.bone.name);
        }

        private static string SummarizeBones(List<Transform> bones)
        {
            const int limit = 4;
            int count = 0;
            var names = new List<string>();
            for (int i = 0; i < bones.Count && count < limit; i++)
            {
                if (!bones[i]) continue;
                names.Add(bones[i].name);
                count++;
            }
            string text = string.Join(", ", names);
            if (bones.Count > count) text += " … +" + (bones.Count - count);
            return text;
        }

        internal static Color BoneColor(AvatarPreviewBoneColor state)
        {
            switch (state)
            {
                case AvatarPreviewBoneColor.Merge: return new Color(1f, 0.68f, 0.2f, 0.96f);
                case AvatarPreviewBoneColor.Protected: return new Color(0.48f, 0.64f, 0.76f, 0.96f);
                default: return EditorGUIUtility.isProSkin
                    ? new Color(0.78f, 0.81f, 0.86f, 0.82f)
                    : new Color(0.25f, 0.29f, 0.34f, 0.92f);
            }
        }

        public void Dispose() => Clear();
    }
}
