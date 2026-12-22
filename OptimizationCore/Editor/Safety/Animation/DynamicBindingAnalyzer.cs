using System;
using System.Collections.Generic;
using UnityEditor;
using UnityEngine;

namespace SHIKI.AvatarOptimization.Safety.Animation
{
    public sealed class DynamicBlendShapeUsage
    {
        public float MinValue;
        public float MaxValue;
        public bool IsConstant => Mathf.Abs(MaxValue - MinValue) <= 1e-4f;
        public readonly List<string> Sources = new List<string>();
    }

    public sealed class DynamicBindingSummary
    {
        public readonly Dictionary<Transform, bool> CanBecomeInactiveMap = new Dictionary<Transform, bool>();
        public readonly Dictionary<Transform, bool> CanBecomeActiveMap = new Dictionary<Transform, bool>();
        public readonly Dictionary<Renderer, string> DynamicHideOrTransparentReasons = new Dictionary<Renderer, string>();
        public readonly Dictionary<(Renderer, string), DynamicBlendShapeUsage> BlendShapes =
            new Dictionary<(Renderer, string), DynamicBlendShapeUsage>();
        public readonly HashSet<Transform> AnimatedTransforms = new HashSet<Transform>();
        public readonly HashSet<Component> AnimatedPhysBones = new HashSet<Component>();
        public readonly HashSet<Renderer> MaterialAnimatedRenderers = new HashSet<Renderer>();
        public readonly HashSet<Renderer> UvAnimatedRenderers = new HashSet<Renderer>();
        public readonly HashSet<Renderer> CanEnableRenderers = new HashSet<Renderer>();

        public bool CanBecomeInactive(Transform t)
        {
            for (var cur = t; cur; cur = cur.parent)
                if (CanBecomeInactiveMap.TryGetValue(cur, out bool v) && v) return true;
            return false;
        }

        public bool CanBecomeActive(Transform t)
        {
            for (var cur = t; cur; cur = cur.parent)
                if (CanBecomeActiveMap.TryGetValue(cur, out bool v) && v) return true;
            return false;
        }
    }

    public static class DynamicBindingAnalyzer
    {
        public static DynamicBindingSummary Analyze(GameObject root, IEnumerable<CollectedClipEntry> clips)
        {
            var summary = new DynamicBindingSummary();
            if (!root || clips == null) return summary;

            foreach (var entry in clips)
            {
                if (entry == null || !entry.Clip) continue;
                var clip = entry.Clip;

                foreach (var binding in AnimationUtility.GetCurveBindings(clip))
                {
                    var target = string.IsNullOrEmpty(binding.path) ? root.transform : root.transform.Find(binding.path);
                    if (!target) continue;

                    var curve = AnimationUtility.GetEditorCurve(clip, binding);
                    if (!GetMinMax(curve, out float minVal, out float maxVal))
                    {
                        // Unknown values are treated conservatively: the target may be shown or hidden.
                        minVal = 0f;
                        maxVal = 1f;
                    }

                    if (binding.propertyName == "m_IsActive")
                    {
                        if (minVal <= 0.5f) summary.CanBecomeInactiveMap[target] = true;
                        if (maxVal > 0.5f) summary.CanBecomeActiveMap[target] = true;
                    }
                    else if (binding.propertyName == "m_Enabled")
                    {
                        var r = target.GetComponent<Renderer>();
                        if (r && minVal <= 0.5f)
                            AddRendererReason(summary, r, $"Renderer.m_Enabled animated to 0 in {clip.name}");
                        if (maxVal > 0.5f)
                        {
                            var boundRenderer = FindBoundRenderer(target, binding.type);
                            if (boundRenderer) summary.CanEnableRenderers.Add(boundRenderer);
                        }
                        var pb = target.GetComponent(CorePhysicsConstants.VrcPhysBoneSimpleName);
                        if (pb) summary.AnimatedPhysBones.Add(pb);
                    }
                    else if (binding.propertyName.StartsWith("blendShape.", StringComparison.Ordinal))
                    {
                        string bsName = binding.propertyName.Substring("blendShape.".Length);
                        var r = target.GetComponent<Renderer>();
                        if (r)
                        {
                            var key = (r, bsName);
                            if (!summary.BlendShapes.TryGetValue(key, out var usage))
                            {
                                usage = new DynamicBlendShapeUsage { MinValue = minVal, MaxValue = maxVal };
                                summary.BlendShapes[key] = usage;
                            }
                            else
                            {
                                usage.MinValue = Mathf.Min(usage.MinValue, minVal);
                                usage.MaxValue = Mathf.Max(usage.MaxValue, maxVal);
                            }
                            usage.Sources.Add(entry.OriginPath);
                        }
                    }
                    else if (binding.propertyName.StartsWith("material.", StringComparison.Ordinal))
                    {
                        var r = target.GetComponent<Renderer>();
                        if (r)
                        {
                            summary.MaterialAnimatedRenderers.Add(r);
                            if (binding.propertyName.IndexOf("_ST", StringComparison.OrdinalIgnoreCase) >= 0 ||
                                binding.propertyName.IndexOf("scale", StringComparison.OrdinalIgnoreCase) >= 0 ||
                                binding.propertyName.IndexOf("offset", StringComparison.OrdinalIgnoreCase) >= 0)
                                summary.UvAnimatedRenderers.Add(r);
                        }
                        if (r && IsTransparencyOrDissolveProperty(binding.propertyName))
                            AddRendererReason(summary, r, $"Shader property {binding.propertyName} animated in {clip.name}");
                    }
                    else if (binding.type == typeof(Transform) || binding.propertyName.StartsWith("m_Local", StringComparison.Ordinal))
                    {
                        summary.AnimatedTransforms.Add(target);
                        if (binding.propertyName.StartsWith("m_LocalScale", StringComparison.Ordinal) && minVal <= 0.01f)
                        {
                            foreach (var r in target.GetComponentsInChildren<Renderer>(true))
                                if (r) AddRendererReason(summary, r, $"Transform scale animated <= 0.01 in {clip.name}");
                        }
                    }
                }

                foreach (var objBinding in AnimationUtility.GetObjectReferenceCurveBindings(clip))
                {
                    var target = string.IsNullOrEmpty(objBinding.path) ? root.transform : root.transform.Find(objBinding.path);
                    if (!target) continue;
                    var r = target.GetComponent<Renderer>();
                    if (r)
                    {
                        summary.MaterialAnimatedRenderers.Add(r);
                        AddRendererReason(summary, r, $"Material/ObjectReference swap ({objBinding.propertyName}) in {clip.name}");
                    }
                }
            }

            return summary;
        }

        private static Renderer FindBoundRenderer(Transform target, Type bindingType)
        {
            if (!target || bindingType == null || !typeof(Renderer).IsAssignableFrom(bindingType)) return null;
            var renderers = target.GetComponents<Renderer>();
            for (int i = 0; i < renderers.Length; i++)
            {
                var renderer = renderers[i];
                if (renderer && bindingType.IsInstanceOfType(renderer)) return renderer;
            }
            return null;
        }

        private static void AddRendererReason(DynamicBindingSummary summary, Renderer r, string reason)
        {
            if (!summary.DynamicHideOrTransparentReasons.ContainsKey(r))
                summary.DynamicHideOrTransparentReasons[r] = reason;
        }

        private static bool IsTransparencyOrDissolveProperty(string prop)
        {
            return prop.IndexOf("Alpha", StringComparison.OrdinalIgnoreCase) >= 0 ||
                   prop.IndexOf("Dissolve", StringComparison.OrdinalIgnoreCase) >= 0 ||
                   prop.IndexOf("Cutoff", StringComparison.OrdinalIgnoreCase) >= 0 ||
                   prop.EndsWith("_Color.a", StringComparison.OrdinalIgnoreCase) ||
                   prop.EndsWith("_Color.w", StringComparison.OrdinalIgnoreCase);
        }

        private static bool GetMinMax(AnimationCurve curve, out float minVal, out float maxVal)
        {
            if (curve == null || curve.length == 0)
            {
                minVal = maxVal = 0f;
                return false;
            }
            minVal = float.MaxValue;
            maxVal = float.MinValue;
            var keys = curve.keys;
            for (int i = 0; i < keys.Length; i++)
            {
                float v = keys[i].value;
                if (float.IsNaN(v) || float.IsInfinity(v))
                {
                    minVal = maxVal = 0f;
                    return false;
                }
                if (v < minVal) minVal = v;
                if (v > maxVal) maxVal = v;
            }
            return true;
        }
    }
}
