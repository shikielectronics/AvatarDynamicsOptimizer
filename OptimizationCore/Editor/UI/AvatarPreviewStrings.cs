using System;
using System.Collections.Generic;

namespace SHIKI.AvatarOptimization.UI
{
    /// <summary>
    /// Every user-visible string of the shared optimization preview. The caller supplies the
    /// localized text (Avatar Transmute uses <c>NextUi</c>, Avatar Dynamics Optimizer uses
    /// <c>AdoLocalizer</c>) so the shared assembly never owns a vocabulary of its own.
    /// </summary>
    public sealed class AvatarPreviewStrings
    {
        public string Title { get; set; } = "Avatar preview";
        public string Loading { get; set; } = "Preparing avatar preview…";
        public string Controls { get; set; } =
            "Drag to orbit, scroll to zoom, middle-drag or Shift-drag to pan, and double-click to reset.";
        public string ChooseAvatar { get; set; } = "Choose an avatar to show its preview.";
        public string Unavailable { get; set; } = "The avatar preview could not be prepared.";

        public string ResetView { get; set; } = "Reset view";
        public string Front { get; set; } = "Front";
        public string Side { get; set; } = "Side";
        public string Back { get; set; } = "Back";

        public string Wireframe { get; set; } = "Wireframe";
        public string ShowGarments { get; set; } = "Show covering garments";
        public string ShowProtected { get; set; } = "Highlight protected faces";

        public string LegendKept { get; set; } = "Kept";
        public string LegendMerge { get; set; } = "Merged";
        public string LegendProtected { get; set; } = "Protected";

        public string BoneBefore { get; set; } = "Before";
        public string BoneAfter { get; set; } = "After";
        public string ShowAlwaysKeptBones { get; set; } = "Show always-kept bones";

        public string CoverDisabled { get; set; } =
            "Enable hidden-face removal to show its candidates.";
        public string Analyzing { get; set; } = "Analyzing removal candidates…";
        public string AnalysisStopped { get; set; } =
            "Analysis did not finish. Review the settings and try again.";
        public string AnalysisFailed { get; set; } = "Could not analyze removal candidates.";
        public string BoneFailed { get; set; } = "Could not build the bone merge plan.";

        public string BoneHint { get; set; } = "Hover or click a joint to see its name and reason.";
        public string BoneUnknown { get; set; } = "unknown bone";

        public string BonePreviewTitle { get; set; } = "Bone preview";
        public string BonePreviewEmpty { get; set; } = "No bone preview yet.";
        public string UpdatePreview { get; set; } = "Update preview";
        public string ClearPreview { get; set; } = "Clear";
        public string BonePreviewStale { get; set; } = "Settings changed. Update the preview.";

        public Func<int, int, string> FaceCounts { get; set; } =
            (removed, protectedFaces) => $"Removal candidates: {removed:N0} faces / protected: {protectedFaces:N0}";

        public Func<int, int, string> BoneCounts { get; set; } =
            (skinBones, estimatedBones) => $"Skin bones {skinBones:N0} → {estimatedBones:N0}";

        public Func<int, string> BoneAfterCounts { get; set; } =
            estimatedBones => $"Skin bones {estimatedBones:N0} (after merge)";

        public Func<int, int, string> BonePlanCounts { get; set; } =
            (safeCandidates, plannedMerges) => $"{safeCandidates:N0} safe candidates / {plannedMerges:N0} planned merges";

        public Func<string, string, string> BoneFoldedReason { get; set; } =
            (bone, folded) => $"{bone} receives {folded}.";

        public Func<string, string, string> BoneMergeReason { get; set; } =
            (bone, target) => $"{bone} will merge into {target}.";

        public Func<string, string> BoneProtectedReason { get; set; } =
            bone => $"{bone} is protected by humanoid, spring, constraint, animation, or safety rules.";

        public Func<string, string> BoneKeptReason { get; set; } =
            bone => $"{bone} is kept by the current merge mode and safety rules.";

        public string[] CameraViews => new[] { Front, Side, Back };
    }

    /// <summary>
    /// Immutable snapshot of the last successful bone merge analysis, so callers can show a result
    /// card without referencing the core preview types.
    /// </summary>
    public sealed class AvatarBonePreviewSummary
    {
        public AvatarBonePreviewSummary(int skinBones, int safeCandidates, int plannedMerges,
            int estimatedBones, IReadOnlyList<string> merges, IReadOnlyList<string> notes, bool isStale)
        {
            SkinBones = skinBones;
            SafeCandidates = safeCandidates;
            PlannedMerges = plannedMerges;
            EstimatedBones = estimatedBones;
            Merges = merges ?? Array.Empty<string>();
            Notes = notes ?? Array.Empty<string>();
            IsStale = isStale;
        }

        public int SkinBones { get; }
        public int SafeCandidates { get; }
        public int PlannedMerges { get; }
        public int EstimatedBones { get; }
        public IReadOnlyList<string> Merges { get; }
        public IReadOnlyList<string> Notes { get; }
        public bool IsStale { get; }
    }
}
