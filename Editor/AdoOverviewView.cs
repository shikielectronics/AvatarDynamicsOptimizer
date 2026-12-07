using System;
using SHIKI.AvatarOptimization;
using SHIKI.UI;
using SHIKI.UI.Icons;
using UnityEngine;
using UnityEngine.UIElements;

namespace SHIKI.ADO.Editor
{
    /// <summary>Builds the ADO overview cards: a summary header and grouped, equal-width metric tiles.</summary>
    internal static class AdoOverviewView
    {
        private enum Metric
        {
            Triangles, Vertices, SkinnedMeshes, MaterialSlots, Bones, BlendShapes, PhysBones, AffectedTransforms
        }

        internal const int TilesPerGroup = 4;

        /// <summary>Execution mode and the current profile as one compact header card.</summary>
        internal static VisualElement BuildSummary(bool ndmfActive, AdoProfileData profile, OptimizationReport last,
            Func<string, string> t)
        {
            var card = new ShikiCard(null) { name = "ado-overview-summary" };
            card.Header.style.display = DisplayStyle.None;
            card.AddToClassList("ado-surface");
            card.AddToClassList("ado-summary");

            var columns = new VisualElement();
            columns.AddToClassList("ado-summary__columns");
            card.Body.Add(columns);

            var mode = Column(t("overview_execution"));
            var modeRow = new VisualElement();
            modeRow.AddToClassList("ado-summary__row");
            var dot = new VisualElement();
            dot.AddToClassList("shiki-status-dot");
            dot.AddToClassList("shiki-status--ok");
            dot.AddToClassList("ado-summary__dot");
            modeRow.Add(dot);
            modeRow.Add(Text(ndmfActive ? t("execution_ndmf") : t("execution_standalone"), "ado-summary__mode"));
            mode.Add(modeRow);
            columns.Add(mode);

            var profileColumn = Column(t("overview_profile"));
            var chips = new VisualElement();
            chips.AddToClassList("ado-summary__chips");
            chips.Add(Chip(t("page_polygons"), profile.reducePolygons, t));
            chips.Add(Chip(t("page_coveredfaces"), profile.removeCoveredFaces, t));
            chips.Add(Chip(t("page_bones"), profile.boneMergeMode != 0, t));
            profileColumn.Add(chips);
            columns.Add(profileColumn);

            var footer = new VisualElement();
            footer.AddToClassList("ado-summary__footer");
            footer.Add(new ShikiSeparator());
            string runText = last != null
                ? AdoLocalizer.Format("report_summary", last.passes.Count, last.findings.Count)
                : t("overview_no_run");
            var run = Text(runText, "ado-summary__run");
            run.name = "ado-overview-run";
            footer.Add(run);
            card.Body.Add(footer);
            return card;
        }

        /// <summary>Two groups of four tiles. Tiles navigate to the page that edits them.</summary>
        internal static VisualElement BuildStats(AvatarMetricsSnapshot before, AvatarMetricsSnapshot after,
            PerformanceRankBudget budget, Func<string, string> t, Action<string> navigate)
        {
            var root = new VisualElement { name = "ado-overview-stats-root" };
            root.AddToClassList("ado-stats");
            root.RegisterCallback<GeometryChangedEvent>(evt =>
                root.EnableInClassList("ado-stats--narrow", evt.newRect.width < 620f));

            root.Add(Group(t("stats_group_mesh"), budget, new[]
            {
                Tile(Metric.Triangles, before, after, budget, t, navigate),
                Tile(Metric.Vertices, before, after, budget, t, navigate),
                Tile(Metric.SkinnedMeshes, before, after, budget, t, navigate),
                Tile(Metric.MaterialSlots, before, after, budget, t, navigate)
            }, t));
            root.Add(Group(t("stats_group_rig"), null, new[]
            {
                Tile(Metric.Bones, before, after, budget, t, navigate),
                Tile(Metric.BlendShapes, before, after, budget, t, navigate),
                Tile(Metric.PhysBones, before, after, budget, t, navigate),
                Tile(Metric.AffectedTransforms, before, after, budget, t, navigate)
            }, t));
            return root;
        }

        private static VisualElement Group(string title, PerformanceRankBudget budget, VisualElement[] tiles,
            Func<string, string> t)
        {
            var group = new VisualElement();
            group.AddToClassList("ado-stats__group");
            var header = new VisualElement();
            header.AddToClassList("ado-stats__group-header");
            header.Add(Text(title, "ado-stats__group-title"));
            if (budget != null && !string.IsNullOrEmpty(budget.label))
                header.Add(new ShikiBadge(AdoLocalizer.Format("stat_target", budget.label), ShikiBadgeVariant.Accent));
            group.Add(header);

            var grid = new VisualElement();
            grid.AddToClassList("ado-stats__grid");
            foreach (var tile in tiles)
            {
                var cell = new VisualElement();
                cell.AddToClassList("ado-stat-cell");
                cell.Add(tile);
                grid.Add(cell);
            }
            group.Add(grid);
            return group;
        }

        private static VisualElement Tile(Metric metric, AvatarMetricsSnapshot before, AvatarMetricsSnapshot after,
            PerformanceRankBudget budget, Func<string, string> t, Action<string> navigate)
        {
            var tile = new ShikiCard(null) { name = "ado-stat-" + metric, Interactive = true };
            tile.Header.style.display = DisplayStyle.None;
            tile.AddToClassList("ado-stat");
            tile.focusable = true;
            tile.tabIndex = 0;
            string page = TargetPage(metric);
            if (navigate != null && page != null)
            {
                tile.AddManipulator(new Clickable(() => navigate(page)));
                tile.RegisterCallback<KeyDownEvent>(evt =>
                {
                    if (evt.keyCode != KeyCode.Return && evt.keyCode != KeyCode.KeypadEnter &&
                        evt.keyCode != KeyCode.Space) return;
                    navigate(page);
                    evt.StopPropagation();
                });
            }

            var head = new VisualElement();
            head.AddToClassList("ado-stat__head");
            head.Add(new SvgIcon(IconName(metric)) { Size = 14f });
            head[0].AddToClassList("ado-stat__icon");
            head.Add(Text(LabelOf(metric, t), "ado-stat__label"));
            tile.Body.Add(head);

            bool measured = before != null;
            double value = measured ? Value(metric, before) : 0d;
            var number = Text(measured ? value.ToString("N0") : "–", "ado-stat__value");
            number.name = "ado-stat-value";
            tile.Body.Add(number);

            var foot = new VisualElement();
            foot.AddToClassList("ado-stat__foot");
            if (measured && after != null)
            {
                double next = Value(metric, after);
                double delta = next - value;
                string percent = value > 0 ? $" ({delta / value:+0%;-0%;0%})" : string.Empty;
                foot.Add(Text("→ " + next.ToString("N0"), "ado-stat__hint"));
                foot.Add(new ShikiBadge($"{delta:+#,0;-#,0;0}{percent}",
                    delta < 0 ? ShikiBadgeVariant.Success : ShikiBadgeVariant.Neutral));
            }
            else if (budget != null && Limit(metric, budget) is double limit && limit > 0d)
            {
                foot.Add(Text(AdoLocalizer.Format("stat_limit", limit.ToString("N0")), "ado-stat__hint"));
            }
            tile.Body.Add(foot);

            if (budget != null && measured && Limit(metric, budget) is double max && max > 0d)
            {
                double ratio = value / max;
                var bar = new VisualElement();
                bar.AddToClassList("ado-stat__bar");
                var fill = new VisualElement();
                fill.AddToClassList("ado-stat__bar-fill");
                fill.AddToClassList(ratio > 1d ? "ado-stat__bar-fill--over"
                    : ratio > 0.85d ? "ado-stat__bar-fill--warn" : "ado-stat__bar-fill--ok");
                fill.style.width = Length.Percent((float)Math.Min(1d, Math.Max(0.02d, ratio)) * 100f);
                bar.Add(fill);
                tile.Body.Add(bar);
            }
            return tile;
        }

        private static VisualElement Column(string caption)
        {
            var column = new VisualElement();
            column.AddToClassList("ado-summary__column");
            column.Add(Text(caption, "ado-summary__caption"));
            return column;
        }

        private static VisualElement Chip(string label, bool on, Func<string, string> t) =>
            new ShikiBadge(label + " · " + (on ? t("on") : t("off")),
                on ? ShikiBadgeVariant.Success : ShikiBadgeVariant.Neutral);

        private static Label Text(string text, string className)
        {
            var label = new Label(text);
            label.AddToClassList(className);
            return label;
        }

        private static double Value(Metric metric, AvatarMetricsSnapshot s)
        {
            switch (metric)
            {
                case Metric.Triangles: return s.triangles;
                case Metric.Vertices: return s.vertices;
                case Metric.SkinnedMeshes: return s.skinnedMeshRenderers;
                case Metric.MaterialSlots: return s.materialSlots;
                case Metric.Bones: return s.bones;
                case Metric.BlendShapes: return s.blendShapes;
                case Metric.PhysBones: return s.physBones;
                default: return s.affectedTransforms;
            }
        }

        private static double? Limit(Metric metric, PerformanceRankBudget b)
        {
            switch (metric)
            {
                case Metric.Triangles: return b.triangles;
                case Metric.SkinnedMeshes: return b.skinnedMeshes;
                case Metric.MaterialSlots: return b.materialSlots;
                case Metric.Bones: return b.bones;
                case Metric.PhysBones: return b.physBones;
                case Metric.AffectedTransforms: return b.affectedTransforms;
                default: return null;
            }
        }

        private static string IconName(Metric metric)
        {
            switch (metric)
            {
                case Metric.Triangles: return "triangle";
                case Metric.Vertices: return "command";
                case Metric.SkinnedMeshes: return "scan-face";
                case Metric.MaterialSlots: return "palette";
                case Metric.Bones: return "bone";
                case Metric.BlendShapes: return "smile";
                case Metric.PhysBones: return "wind";
                default: return "swap";
            }
        }

        private static string TargetPage(Metric metric)
        {
            switch (metric)
            {
                case Metric.Triangles:
                case Metric.Vertices: return "Polygons";
                case Metric.SkinnedMeshes:
                case Metric.MaterialSlots: return "Meshes";
                case Metric.Bones: return "Bones";
                default: return "Structure";
            }
        }

        private static string LabelOf(Metric metric, Func<string, string> t)
        {
            switch (metric)
            {
                case Metric.Triangles: return t("triangles");
                case Metric.Vertices: return t("vertices");
                case Metric.SkinnedMeshes: return t("skinned_meshes");
                case Metric.MaterialSlots: return t("material_slots");
                case Metric.Bones: return t("bones");
                case Metric.BlendShapes: return t("blend_shapes");
                case Metric.PhysBones: return t("physbones");
                default: return t("affected_transforms");
            }
        }
    }
}
