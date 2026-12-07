using System;
using System.Collections.Generic;
using UnityEditor;
using UnityEngine;

namespace SHIKI.AvatarOptimization.Safety.Animation
{
    public sealed class AnimatorSourceEntry
    {
        public RuntimeAnimatorController Controller { get; }
        public AnimationClip DirectClip { get; }
        public string OriginLabel { get; }
        public Component Referrer { get; }

        public AnimatorSourceEntry(RuntimeAnimatorController controller, AnimationClip directClip,
            string originLabel, Component referrer)
        {
            Controller = controller;
            DirectClip = directClip;
            OriginLabel = originLabel ?? "";
            Referrer = referrer;
        }
    }

    public static class AnimatorSourceCollector
    {
        public static List<AnimatorSourceEntry> Collect(GameObject root)
        {
            var results = new List<AnimatorSourceEntry>();
            if (!root) return results;

            var seenControllers = new HashSet<RuntimeAnimatorController>();
            var seenClips = new HashSet<AnimationClip>();

            foreach (var animator in root.GetComponentsInChildren<Animator>(true))
            {
                if (!animator || !animator.runtimeAnimatorController) continue;
                if (seenControllers.Add(animator.runtimeAnimatorController))
                    results.Add(new AnimatorSourceEntry(animator.runtimeAnimatorController, null,
                        $"Animator:{animator.name}", animator));
            }

            foreach (var component in root.GetComponentsInChildren<Component>(true))
            {
                if (!component) continue;
                string typeName = component.GetType().Name;
                if (typeName == "VRCAvatarDescriptor")
                    CollectVrcPlayableLayers(component, results, seenControllers);
                else if (!(component is Transform) && !(component is Animator) && !(component is Renderer))
                    CollectExternalSerializedAnimations(component, results, seenControllers, seenClips);
            }

            return results;
        }

        private static void CollectVrcPlayableLayers(Component descriptor,
            List<AnimatorSourceEntry> results, HashSet<RuntimeAnimatorController> seen)
        {
            try
            {
                using var so = new SerializedObject(descriptor);
                CollectLayerArray(so.FindProperty("baseAnimationLayers"), "VRCBaseLayer", descriptor, results, seen);
                CollectLayerArray(so.FindProperty("specialAnimationLayers"), "VRCSpecialLayer", descriptor, results, seen);
            }
            catch
            {
                // Ignore if descriptor cannot be serialized
            }
        }

        private static void CollectLayerArray(SerializedProperty layers, string prefix, Component descriptor,
            List<AnimatorSourceEntry> results, HashSet<RuntimeAnimatorController> seen)
        {
            if (layers == null || !layers.isArray) return;
            for (int i = 0; i < layers.arraySize; i++)
            {
                var layer = layers.GetArrayElementAtIndex(i);
                var isDefault = layer.FindPropertyRelative("isDefault");
                if (isDefault != null && isDefault.boolValue) continue;
                var ctrlProp = layer.FindPropertyRelative("animatorController");
                var ctrl = ctrlProp?.objectReferenceValue as RuntimeAnimatorController;
                if (!ctrl || !seen.Add(ctrl)) continue;
                var typeProp = layer.FindPropertyRelative("type");
                string layerName = typeProp != null && typeProp.enumValueIndex >= 0 && typeProp.enumValueIndex < typeProp.enumNames.Length
                    ? typeProp.enumNames[typeProp.enumValueIndex]
                    : i.ToString();
                results.Add(new AnimatorSourceEntry(ctrl, null, $"{prefix}:{layerName}", descriptor));
            }
        }

        private static void CollectExternalSerializedAnimations(Component component, List<AnimatorSourceEntry> results,
            HashSet<RuntimeAnimatorController> seenControllers, HashSet<AnimationClip> seenClips)
        {
            try
            {
                using var so = new SerializedObject(component);
                var prop = so.GetIterator();
                while (prop.NextVisible(true))
                {
                    if (prop.propertyType != SerializedPropertyType.ObjectReference) continue;
                    var obj = prop.objectReferenceValue;
                    if (!obj) continue;
                    if (obj is RuntimeAnimatorController ctrl && seenControllers.Add(ctrl))
                        results.Add(new AnimatorSourceEntry(ctrl, null, $"{component.GetType().Name}.{prop.propertyPath}", component));
                    else if (obj is AnimationClip clip && seenClips.Add(clip))
                        results.Add(new AnimatorSourceEntry(null, clip, $"{component.GetType().Name}.{prop.propertyPath}", component));
                }
            }
            catch
            {
                // Ignore unserializable components
            }
        }
    }
}
