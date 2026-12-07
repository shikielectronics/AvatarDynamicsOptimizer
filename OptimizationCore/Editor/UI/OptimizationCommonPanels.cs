using System;
using System.Globalization;
using SHIKI.UI;
using UnityEngine;
using UnityEngine.UIElements;

namespace SHIKI.AvatarOptimization.UI
{
    /// <summary>
    /// Small, dependency-free control factories shared by the Avatar Dynamics Optimizer settings
    /// pages. All numeric presentation follows the Avatar Transmute rules: ratios as percent,
    /// distances with metres, and counts grouped with <c>N0</c>.
    /// </summary>
    public static class OptimizationCommonPanels
    {
        public static VisualElement CreateStatsGrid(AvatarMetricsSnapshot before, AvatarMetricsSnapshot after,
            Func<string, string> localize = null)
        {
            var grid = new VisualElement();
            grid.style.flexDirection = FlexDirection.Row;
            grid.style.flexWrap = Wrap.Wrap;
            AddStat(grid, L(localize, "Triangles", "triangles"), before?.triangles.ToString("N0") ?? "-",
                after?.triangles.ToString("N0"));
            AddStat(grid, L(localize, "Vertices", "vertices"), before?.vertices.ToString("N0") ?? "-",
                after?.vertices.ToString("N0"));
            AddStat(grid, L(localize, "SMR", "skinned_meshes"), before?.skinnedMeshRenderers.ToString("N0") ?? "-",
                after?.skinnedMeshRenderers.ToString("N0"));
            AddStat(grid, L(localize, "Material Slots", "material_slots"),
                before?.materialSlots.ToString("N0") ?? "-", after?.materialSlots.ToString("N0"));
            AddStat(grid, L(localize, "Bones", "bones"), before?.bones.ToString("N0") ?? "-",
                after?.bones.ToString("N0"));
            AddStat(grid, L(localize, "BlendShapes", "blend_shapes"), before?.blendShapes.ToString("N0") ?? "-",
                after?.blendShapes.ToString("N0"));
            AddStat(grid, L(localize, "PhysBones", "physbones"), before?.physBones.ToString("N0") ?? "-",
                after?.physBones.ToString("N0"));
            AddStat(grid, L(localize, "Affected Transforms", "affected_transforms"),
                before?.affectedTransforms.ToString("N0") ?? "-", after?.affectedTransforms.ToString("N0"));
            return grid;
        }

        /// <summary>A switch that reports its new value immediately.</summary>
        public static ShikiSwitch Switch(bool value, Action<bool> changed)
        {
            var control = new ShikiSwitch();
            control.SetValueWithoutNotify(value);
            control.RegisterValueChangedCallback(evt => changed?.Invoke(evt.newValue));
            return control;
        }

        /// <summary>A select whose index is reported immediately.</summary>
        public static ShikiSelect Select(string[] choices, int index, Action<int> changed)
        {
            var control = new ShikiSelect(choices, Mathf.Clamp(index, 0, Mathf.Max(0, choices.Length - 1)));
            control.RegisterValueChangedCallback(evt => changed?.Invoke(evt.newValue));
            return control;
        }

        /// <summary>An integer slider with a hidden number field and an <c>N0</c> value label.</summary>
        public static VisualElement IntControl(int value, int minimum, int maximum, int step,
            Action<int> changed, string suffix = null)
        {
            int safeMaximum = Mathf.Max(maximum, minimum + Mathf.Max(1, step));
            int safeValue = Mathf.Clamp(value, minimum, safeMaximum);
            var label = ValueLabel(FormatCount(safeValue) + suffix);
            var slider = new ShikiSlider(minimum, safeMaximum, step, safeValue);
            HideNumberField(slider);
            slider.style.flexGrow = 1f;
            slider.RegisterValueChangedCallback(evt =>
            {
                int next = Mathf.RoundToInt(evt.newValue);
                label.text = FormatCount(next) + suffix;
                changed?.Invoke(next);
            });
            return Row(slider, label);
        }

        /// <summary>A ratio (0..1) shown and edited as whole percent.</summary>
        public static VisualElement PercentControl(float ratio, Action<float> changed, float minimum = 0.01f)
        {
            float safeMinimum = Mathf.Clamp(minimum, 0.01f, 1f);
            int percentMinimum = Mathf.RoundToInt(safeMinimum * 100f);
            float safeRatio = Mathf.Clamp(ratio, safeMinimum, 1f);
            int percent = Mathf.RoundToInt(safeRatio * 100f);
            var label = ValueLabel(percent.ToString(CultureInfo.InvariantCulture) + "%");
            var slider = new ShikiSlider(percentMinimum, 100f, 1f, percent);
            HideNumberField(slider);
            slider.style.flexGrow = 1f;
            slider.RegisterValueChangedCallback(evt =>
            {
                int next = Mathf.RoundToInt(evt.newValue);
                label.text = next.ToString(CultureInfo.InvariantCulture) + "%";
                changed?.Invoke(next / 100f);
            });
            return Row(slider, label);
        }

        /// <summary>A float control with a caller-formatted value label (percent, metres, factor).</summary>
        public static VisualElement FloatControl(float value, float minimum, float maximum, float step,
            Action<float> changed, Func<float, string> format)
        {
            float safeMaximum = Mathf.Max(maximum, minimum + Mathf.Max(step, 0.0001f));
            float safeValue = Mathf.Clamp(value, minimum, safeMaximum);
            var label = ValueLabel((format ?? DefaultFormat)(safeValue));
            var slider = new ShikiSlider(minimum, safeMaximum, step, safeValue);
            HideNumberField(slider);
            slider.style.flexGrow = 1f;
            slider.RegisterValueChangedCallback(evt =>
            {
                float next = evt.newValue;
                label.text = (format ?? DefaultFormat)(next);
                changed?.Invoke(next);
            });
            return Row(slider, label);
        }

        /// <summary>A slider in whole megabytes with a <c>MB</c> value label.</summary>
        public static VisualElement MegabyteControl(float value, float maximum, Action<float> changed)
        {
            var label = ValueLabel(Mathf.RoundToInt(value).ToString(CultureInfo.InvariantCulture) + " MB");
            var slider = new ShikiSlider(0f, Mathf.Max(1f, maximum), 1f, Mathf.Clamp(value, 0f, maximum));
            HideNumberField(slider);
            slider.style.flexGrow = 1f;
            slider.RegisterValueChangedCallback(evt =>
            {
                float next = Mathf.Round(evt.newValue);
                label.text = Mathf.RoundToInt(next).ToString(CultureInfo.InvariantCulture) + " MB";
                changed?.Invoke(next);
            });
            return Row(slider, label);
        }

        public static ShikiTextField PathField(string value, string placeholder, Action<string> changed)
        {
            var field = new ShikiTextField(placeholder);
            field.SetValueWithoutNotify(value ?? string.Empty);
            field.RegisterValueChangedCallback(evt => changed?.Invoke(evt.newValue ?? string.Empty));
            return field;
        }

        private static void HideNumberField(ShikiSlider slider)
        {
            slider.NumberField.style.display = DisplayStyle.None;
            slider.RangeControl.style.flexGrow = 1f;
        }

        private static VisualElement Row(params VisualElement[] children)
        {
            var row = new VisualElement();
            row.style.flexDirection = FlexDirection.Row;
            row.style.alignItems = Align.Center;
            foreach (var child in children)
            {
                if (child == null) continue;
                child.style.flexShrink = 0f;
                row.Add(child);
            }
            return row;
        }

        private static Label ValueLabel(string text)
        {
            var label = new Label(text);
            label.style.minWidth = 64f;
            label.style.marginLeft = 8f;
            label.style.unityTextAlign = TextAnchor.MiddleRight;
            label.style.whiteSpace = WhiteSpace.NoWrap;
            return label;
        }

        private static string FormatCount(int value) =>
            value.ToString("N0", CultureInfo.InvariantCulture);

        private static string DefaultFormat(float value) =>
            value.ToString("0.###", CultureInfo.InvariantCulture);

        private static string L(Func<string, string> localize, string english, string fallbackKey = null)
        {
            var localized = localize?.Invoke(fallbackKey ?? english);
            return string.IsNullOrEmpty(localized) ? english : localized;
        }

        private static void AddStat(VisualElement parent, string title, string beforeVal, string afterVal)
        {
            var valueText = string.IsNullOrEmpty(afterVal) ? beforeVal : $"{beforeVal} → {afterVal}";
            var card = new ShikiCard(title);
            card.style.minWidth = 140;
            card.style.marginRight = 8;
            card.style.marginBottom = 8;
            card.Add(new Label(valueText));
            parent.Add(card);
        }
    }
}
