using System;
using System.Collections.Generic;
using UnityEditor;
using UnityEditor.Animations;
using UnityEngine;

namespace SHIKI.AvatarOptimization.Safety.Animation
{
    public sealed class BindingRemapPlan
    {
        public readonly Dictionary<string, string> TransformPathMap = new Dictionary<string, string>(StringComparer.Ordinal);
        public readonly Dictionary<(string path, string oldName), string> BlendShapeNameMap = new Dictionary<(string, string), string>();
        public readonly Dictionary<(string oldPath, int oldSlot), (string newPath, int newSlot)> MaterialSlotMap =
            new Dictionary<(string, int), (string, int)>();

        public bool HasChanges => TransformPathMap.Count > 0 || BlendShapeNameMap.Count > 0 || MaterialSlotMap.Count > 0;
    }

    public sealed class RemapResult
    {
        public int ClonedClips;
        public int ClonedControllers;
        public int RemappedBindings;
    }

    public static class AnimationBindingRemapper
    {
        private const string MaterialArrayPrefix = "m_Materials.Array.data[";

        public static RemapResult RemapWorkingAvatar(GameObject workingRoot, BindingRemapPlan plan, AssetCloneRegistry registry)
        {
            var result = new RemapResult();
            if (!workingRoot || plan == null) return result;

            var clipCache = new Dictionary<AnimationClip, AnimationClip>();
            var controllerCache = new Dictionary<RuntimeAnimatorController, RuntimeAnimatorController>();

            foreach (var animator in workingRoot.GetComponentsInChildren<Animator>(true))
            {
                if (!animator || !animator.runtimeAnimatorController) continue;
                var remapped = RemapController(animator.runtimeAnimatorController, plan, clipCache, controllerCache, registry, result);
                if (remapped && remapped != animator.runtimeAnimatorController)
                    animator.runtimeAnimatorController = remapped;
            }

            RemapAvatarDescriptorLayers(workingRoot, plan, clipCache, controllerCache, registry, result);
            return result;
        }

        private static RuntimeAnimatorController RemapController(RuntimeAnimatorController controller,
            BindingRemapPlan plan, Dictionary<AnimationClip, AnimationClip> clipCache,
            Dictionary<RuntimeAnimatorController, RuntimeAnimatorController> controllerCache,
            AssetCloneRegistry registry, RemapResult result)
        {
            if (!controller) return controller;
            if (controllerCache.TryGetValue(controller, out var cached)) return cached;

            var remapped = RemapControllerCore(controller, plan, clipCache, controllerCache, registry, result);
            controllerCache[controller] = remapped;
            return remapped;
        }

        private static RuntimeAnimatorController RemapControllerCore(RuntimeAnimatorController controller,
            BindingRemapPlan plan, Dictionary<AnimationClip, AnimationClip> clipCache,
            Dictionary<RuntimeAnimatorController, RuntimeAnimatorController> controllerCache,
            AssetCloneRegistry registry, RemapResult result)
        {
            if (controller is AnimatorOverrideController over)
            {
                var baseCtrl = over.runtimeAnimatorController
                    ? RemapController(over.runtimeAnimatorController, plan, clipCache, controllerCache, registry, result)
                    : null;
                var pairs = new List<KeyValuePair<AnimationClip, AnimationClip>>();
                over.GetOverrides(pairs);
                bool changed = baseCtrl != over.runtimeAnimatorController;
                for (int i = 0; i < pairs.Count; i++)
                {
                    var val = pairs[i].Value;
                    if (!val) continue;
                    var newVal = RemapClip(val, plan, clipCache, registry, result);
                    if (newVal != val)
                    {
                        pairs[i] = new KeyValuePair<AnimationClip, AnimationClip>(pairs[i].Key, newVal);
                        changed = true;
                    }
                }
                if (!changed) return controller;
                var cloneOver = new AnimatorOverrideController(baseCtrl);
                cloneOver.name = over.name + "_Remapped";
                cloneOver.ApplyOverrides(pairs);
                registry?.RegisterClone(over, cloneOver);
                result.ClonedControllers++;
                return cloneOver;
            }

            if (controller is AnimatorController ac)
            {
                bool anyClipChanged = false;
                foreach (var c in ac.animationClips)
                {
                    if (c && RemapClip(c, plan, clipCache, registry, result) != c)
                        anyClipChanged = true;
                }
                if (!anyClipChanged) return controller;

                var cloneAc = UnityEngine.Object.Instantiate(ac);
                cloneAc.name = ac.name + "_Remapped";
                foreach (var layer in cloneAc.layers)
                    if (layer?.stateMachine) ReplaceClipsInMachine(layer.stateMachine, clipCache);
                registry?.RegisterClone(ac, cloneAc);
                result.ClonedControllers++;
                return cloneAc;
            }

            return controller;
        }

        private static void ReplaceClipsInMachine(AnimatorStateMachine machine, Dictionary<AnimationClip, AnimationClip> clipCache)
        {
            foreach (var cs in machine.states)
            {
                if (cs.state?.motion is AnimationClip c && clipCache.TryGetValue(c, out var nc))
                    cs.state.motion = nc;
                else if (cs.state?.motion is BlendTree bt)
                    ReplaceClipsInBlendTree(bt, clipCache);
            }
            foreach (var sub in machine.stateMachines)
                if (sub.stateMachine) ReplaceClipsInMachine(sub.stateMachine, clipCache);
        }

        private static void ReplaceClipsInBlendTree(BlendTree tree, Dictionary<AnimationClip, AnimationClip> clipCache)
        {
            var children = tree.children;
            bool changed = false;
            for (int i = 0; i < children.Length; i++)
            {
                if (children[i].motion is AnimationClip c && clipCache.TryGetValue(c, out var nc))
                {
                    children[i].motion = nc;
                    changed = true;
                }
                else if (children[i].motion is BlendTree sub)
                {
                    ReplaceClipsInBlendTree(sub, clipCache);
                }
            }
            if (changed) tree.children = children;
        }

        private static AnimationClip RemapClip(AnimationClip source, BindingRemapPlan plan,
            Dictionary<AnimationClip, AnimationClip> clipCache, AssetCloneRegistry registry, RemapResult result)
        {
            if (!source) return source;
            if (clipCache.TryGetValue(source, out var cached)) return cached;

            var floatBindings = AnimationUtility.GetCurveBindings(source);
            var objectBindings = AnimationUtility.GetObjectReferenceCurveBindings(source);
            bool needsClone = false;
            foreach (var b in floatBindings)
            {
                if (plan.TransformPathMap.ContainsKey(b.path)) { needsClone = true; break; }
                if (b.propertyName.StartsWith("blendShape.", StringComparison.Ordinal))
                {
                    string bs = b.propertyName.Substring("blendShape.".Length);
                    if (plan.BlendShapeNameMap.ContainsKey((b.path, bs))) { needsClone = true; break; }
                }
            }
            if (!needsClone)
            {
                foreach (var b in objectBindings)
                {
                    if (plan.TransformPathMap.ContainsKey(b.path)) { needsClone = true; break; }
                    if (TryGetRemappedMaterialBinding(b, plan, out _, out _)) { needsClone = true; break; }
                }
            }

            if (!needsClone)
            {
                clipCache[source] = source;
                return source;
            }

            var clone = UnityEngine.Object.Instantiate(source);
            clone.name = source.name + "_Remapped";

            foreach (var b in floatBindings)
            {
                string newPath = plan.TransformPathMap.TryGetValue(b.path, out var mappedPath) ? mappedPath : b.path;
                string newProp = b.propertyName;
                if (b.propertyName.StartsWith("blendShape.", StringComparison.Ordinal))
                {
                    string bs = b.propertyName.Substring("blendShape.".Length);
                    if (plan.BlendShapeNameMap.TryGetValue((b.path, bs), out var mappedBs))
                        newProp = "blendShape." + mappedBs;
                }
                if (newPath != b.path || newProp != b.propertyName)
                {
                    var curve = AnimationUtility.GetEditorCurve(clone, b);
                    AnimationUtility.SetEditorCurve(clone, b, null);
                    var nb = b;
                    nb.path = newPath;
                    nb.propertyName = newProp;
                    AnimationUtility.SetEditorCurve(clone, nb, curve);
                    result.RemappedBindings++;
                }
            }

            foreach (var b in objectBindings)
            {
                string newPath = b.path;
                string newProp = b.propertyName;
                if (TryGetRemappedMaterialBinding(b, plan, out var mappedMaterialPath, out int mappedSlot))
                {
                    newPath = mappedMaterialPath;
                    newProp = MaterialArrayPrefix + mappedSlot + "]";
                }
                else if (plan.TransformPathMap.TryGetValue(b.path, out var mappedPath))
                {
                    newPath = mappedPath;
                }

                if (newPath != b.path || newProp != b.propertyName)
                {
                    var curve = AnimationUtility.GetObjectReferenceCurve(clone, b);
                    AnimationUtility.SetObjectReferenceCurve(clone, b, null);
                    var nb = b;
                    nb.path = newPath;
                    nb.propertyName = newProp;
                    AnimationUtility.SetObjectReferenceCurve(clone, nb, curve);
                    result.RemappedBindings++;
                }
            }

            registry?.RegisterClone(source, clone);
            result.ClonedClips++;
            clipCache[source] = clone;
            return clone;
        }

        private static bool TryGetRemappedMaterialBinding(EditorCurveBinding binding, BindingRemapPlan plan,
            out string newPath, out int newSlot)
        {
            newPath = null;
            newSlot = -1;
            if (!TryParseMaterialArrayIndex(binding.propertyName, out int oldSlot)) return false;
            if (!plan.MaterialSlotMap.TryGetValue((binding.path, oldSlot), out var mapped)) return false;
            newPath = mapped.newPath;
            newSlot = mapped.newSlot;
            return true;
        }

        public static bool TryParseMaterialArrayIndex(string propertyName, out int slot)
        {
            slot = -1;
            if (string.IsNullOrEmpty(propertyName) ||
                !propertyName.StartsWith(MaterialArrayPrefix, StringComparison.Ordinal) ||
                !propertyName.EndsWith("]", StringComparison.Ordinal))
                return false;
            string number = propertyName.Substring(MaterialArrayPrefix.Length,
                propertyName.Length - MaterialArrayPrefix.Length - 1);
            return int.TryParse(number, out slot) && slot >= 0;
        }

        private static void RemapAvatarDescriptorLayers(GameObject workingRoot, BindingRemapPlan plan,
            Dictionary<AnimationClip, AnimationClip> clipCache,
            Dictionary<RuntimeAnimatorController, RuntimeAnimatorController> controllerCache,
            AssetCloneRegistry registry, RemapResult result)
        {
            foreach (var component in workingRoot.GetComponentsInChildren<Component>(true))
            {
                if (!component) continue;
                if (component.GetType().Name != "VRCAvatarDescriptor") continue;

                try
                {
                    using var so = new SerializedObject(component);
                    bool changed = RemapLayerArray(so.FindProperty("baseAnimationLayers"), plan,
                        clipCache, controllerCache, registry, result);
                    changed |= RemapLayerArray(so.FindProperty("specialAnimationLayers"), plan,
                        clipCache, controllerCache, registry, result);
                    if (changed) so.ApplyModifiedPropertiesWithoutUndo();
                }
                catch (Exception e)
                {
                    Debug.LogWarning($"[ADO] Failed to remap VRCAvatarDescriptor animation layers: {e.Message}");
                }
            }
        }

        private static bool RemapLayerArray(SerializedProperty layers, BindingRemapPlan plan,
            Dictionary<AnimationClip, AnimationClip> clipCache,
            Dictionary<RuntimeAnimatorController, RuntimeAnimatorController> controllerCache,
            AssetCloneRegistry registry, RemapResult result)
        {
            if (layers == null || !layers.isArray) return false;
            bool changed = false;
            for (int i = 0; i < layers.arraySize; i++)
            {
                var layer = layers.GetArrayElementAtIndex(i);
                var controllerProp = layer?.FindPropertyRelative("animatorController");
                if (controllerProp == null || controllerProp.propertyType != SerializedPropertyType.ObjectReference)
                    continue;
                var controller = controllerProp.objectReferenceValue as RuntimeAnimatorController;
                if (!controller) continue;

                var remapped = RemapController(controller, plan, clipCache, controllerCache, registry, result);
                if (remapped && remapped != controller)
                {
                    controllerProp.objectReferenceValue = remapped;
                    changed = true;
                }
            }
            return changed;
        }
    }
}
