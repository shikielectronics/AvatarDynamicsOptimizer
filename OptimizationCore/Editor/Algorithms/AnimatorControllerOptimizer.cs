using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using SHIKI.AvatarOptimization.Safety;
using UnityEditor;
using UnityEditor.Animations;
using UnityEngine;

namespace SHIKI.AvatarOptimization.Algorithms
{
    public sealed class AnimatorOptimizationResult
    {
        public int ControllersOptimized;
        public int EmptyLayersRemoved;
        public int UnreachableStatesRemoved;
        public int ToggleLayersMergedToDirectBlendTree;
        public int UnusedParametersRemoved;
        public bool WriteDefaultsMismatchDetected;
    }

    /// <summary>
    /// Copy-on-Write AnimatorController optimizer (standalone, zero direct VRCSDK references).
    /// Clones source AnimatorControllers and sub-assets before modifying:
    /// 1. Removes empty / no-op layers (preserving Base Layer 0)
    /// 2. Prunes unreachable states and dangling transitions
    /// 3. Merges pure Float-driven 2-state toggle layers into a single Direct BlendTree layer
    /// 4. Removes unused parameters (preserving VRChat built-in parameters)
    /// 5. Reports Write Defaults mismatch warnings in OptimizationReport
    /// </summary>
    public static class AnimatorControllerOptimizer
    {
        private static readonly HashSet<string> VrcBuiltInParameters = new HashSet<string>(StringComparer.Ordinal)
        {
            "IsLocal", "Viseme", "Voice", "GestureLeft", "GestureRight",
            "GestureLeftWeight", "GestureRightWeight", "AngularY",
            "VelocityX", "VelocityY", "VelocityZ", "VelocityMagnitude",
            "Upright", "Grounded", "Seated", "AFK", "TrackingType",
            "VRMode", "MuteSelf", "InStation", "Earmuffs",
            "IsOnFriendsList", "AvatarVersion", "ScaleModified",
            "ScaleFactor", "ScaleFactorInverse", "EyeHeightAsMeters", "EyeHeightAsPercent"
        };

        public static AnimatorOptimizationResult Optimize(GameObject root, OptimizationConfig config,
            OptimizationReport report, AssetCloneRegistry clones)
        {
            var result = new AnimatorOptimizationResult();
            if (!root) return result;
            config ??= new OptimizationConfig();
            clones ??= new AssetCloneRegistry();

            var controllerMap = new Dictionary<AnimatorController, AnimatorController>();

            // 1. Optimize Unity Animator.runtimeAnimatorController
            foreach (var animator in root.GetComponentsInChildren<Animator>(true))
            {
                if (!animator) continue;
                var src = animator.runtimeAnimatorController as AnimatorController;
                if (!src) continue;
                if (!controllerMap.TryGetValue(src, out var opt))
                {
                    opt = OptimizeControllerClone(src, report, clones, result);
                    controllerMap[src] = opt;
                }
                if (opt && opt != src)
                    animator.runtimeAnimatorController = opt;
            }

            // 2. Optimize VRCAvatarDescriptor Playable Layers (via reflection, zero VRCSDK dependency)
            foreach (var comp in root.GetComponentsInChildren<Component>(true))
            {
                if (!comp || comp.GetType().Name != "VRCAvatarDescriptor") continue;
                OptimizeDescriptorLayerArray(comp, "baseAnimationLayers", controllerMap, report, clones, result);
                OptimizeDescriptorLayerArray(comp, "specialAnimationLayers", controllerMap, report, clones, result);
            }

            if (result.ControllersOptimized > 0)
            {
                report?.Add(OptimizationSeverity.Info, "ANIMATOR_OPTIMIZED", root.name,
                    $"Optimized {result.ControllersOptimized} AnimatorController(s): " +
                    $"emptyLayers=-{result.EmptyLayersRemoved}, unreachableStates=-{result.UnreachableStatesRemoved}, " +
                    $"mergedToggleLayers={result.ToggleLayersMergedToDirectBlendTree}, unusedParams=-{result.UnusedParametersRemoved}.");
            }
            return result;
        }

        private static void OptimizeDescriptorLayerArray(Component descriptor, string fieldName,
            Dictionary<AnimatorController, AnimatorController> controllerMap,
            OptimizationReport report, AssetCloneRegistry clones, AnimatorOptimizationResult result)
        {
            var field = descriptor.GetType().GetField(fieldName,
                BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
            if (field == null) return;
            var array = field.GetValue(descriptor) as Array;
            if (array == null) return;

            bool anyModified = false;
            for (int i = 0; i < array.Length; i++)
            {
                object layerBox = array.GetValue(i);
                if (layerBox == null) continue;
                var layerType = layerBox.GetType();
                var ctrlField = layerType.GetField("animatorController",
                    BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                if (ctrlField == null) continue;
                var src = ctrlField.GetValue(layerBox) as AnimatorController;
                if (!src) continue;

                if (!controllerMap.TryGetValue(src, out var opt))
                {
                    opt = OptimizeControllerClone(src, report, clones, result);
                    controllerMap[src] = opt;
                }
                if (opt && opt != src)
                {
                    ctrlField.SetValue(layerBox, opt);
                    array.SetValue(layerBox, i);
                    anyModified = true;
                }
            }
            if (anyModified) field.SetValue(descriptor, array);
        }

        public static AnimatorController OptimizeControllerClone(AnimatorController source,
            OptimizationReport report, AssetCloneRegistry clones, AnimatorOptimizationResult result)
        {
            if (!source) return null;
            var clone = DeepCloneController(source);
            clones?.RegisterClone(source, clone);

            CheckWriteDefaultsConsistency(clone, report, result);

            int emptyRemoved = RemoveEmptyLayers(clone);
            int unreachableRemoved = PruneUnreachableStates(clone);
            int togglesMerged = MergeFloatToggleLayersToDirectBlendTree(clone);
            int paramsRemoved = PruneUnusedParameters(clone);

            result.EmptyLayersRemoved += emptyRemoved;
            result.UnreachableStatesRemoved += unreachableRemoved;
            result.ToggleLayersMergedToDirectBlendTree += togglesMerged;
            result.UnusedParametersRemoved += paramsRemoved;

            bool changed = emptyRemoved > 0 || unreachableRemoved > 0 || togglesMerged > 0 || paramsRemoved > 0;
            if (changed)
            {
                result.ControllersOptimized++;
                return clone;
            }

            UnityEngine.Object.DestroyImmediate(clone);
            return source;
        }

        private static AnimatorController DeepCloneController(AnimatorController source)
        {
            var clone = new AnimatorController { name = source.name + "_ADO_Opt" };
            var srcParams = source.parameters;
            for (int i = 0; i < srcParams.Length; i++)
                clone.AddParameter(srcParams[i]);

            var srcLayers = source.layers;
            var newLayers = new AnimatorControllerLayer[srcLayers.Length];
            for (int i = 0; i < srcLayers.Length; i++)
            {
                var sl = srcLayers[i];
                newLayers[i] = new AnimatorControllerLayer
                {
                    name = sl.name,
                    avatarMask = sl.avatarMask,
                    blendingMode = sl.blendingMode,
                    syncedLayerIndex = sl.syncedLayerIndex,
                    iKPass = sl.iKPass,
                    defaultWeight = sl.defaultWeight,
                    syncedLayerAffectsTiming = sl.syncedLayerAffectsTiming,
                    stateMachine = sl.stateMachine ? CloneStateMachineRecursive(sl.stateMachine) : null
                };
            }
            clone.layers = newLayers;
            return clone;
        }

        private static AnimatorStateMachine CloneStateMachineRecursive(AnimatorStateMachine src)
        {
            var sm = new AnimatorStateMachine
            {
                name = src.name,
                anyStatePosition = src.anyStatePosition,
                entryPosition = src.entryPosition,
                exitPosition = src.exitPosition
            };
            var stateMap = new Dictionary<AnimatorState, AnimatorState>();
            var srcStates = src.states;
            for (int i = 0; i < srcStates.Length; i++)
            {
                var orig = srcStates[i].state;
                if (!orig) continue;
                var copy = sm.AddState(orig.name, srcStates[i].position);
                copy.motion = orig.motion is BlendTree bt ? CloneBlendTreeRecursive(bt) : orig.motion;
                copy.speed = orig.speed;
                copy.speedParameterActive = orig.speedParameterActive;
                copy.speedParameter = orig.speedParameter;
                copy.mirror = orig.mirror;
                copy.mirrorParameterActive = orig.mirrorParameterActive;
                copy.mirrorParameter = orig.mirrorParameter;
                copy.cycleOffset = orig.cycleOffset;
                copy.cycleOffsetParameterActive = orig.cycleOffsetParameterActive;
                copy.cycleOffsetParameter = orig.cycleOffsetParameter;
                copy.timeParameterActive = orig.timeParameterActive;
                copy.timeParameter = orig.timeParameter;
                copy.iKOnFeet = orig.iKOnFeet;
                copy.writeDefaultValues = orig.writeDefaultValues;
                copy.tag = orig.tag;
                stateMap[orig] = copy;
            }
            if (src.defaultState && stateMap.TryGetValue(src.defaultState, out var mappedDefault))
                sm.defaultState = mappedDefault;

            for (int i = 0; i < srcStates.Length; i++)
            {
                var orig = srcStates[i].state;
                if (!orig || !stateMap.TryGetValue(orig, out var st)) continue;
                var origTransitions = orig.transitions;
                for (int t = 0; t < origTransitions.Length; t++)
                {
                    var srcTr = origTransitions[t];
                    if (!srcTr) continue;
                    AnimatorState dst = srcTr.destinationState && stateMap.TryGetValue(srcTr.destinationState, out var mapped)
                        ? mapped : srcTr.destinationState;
                    AnimatorStateTransition tr = srcTr.isExit
                        ? st.AddExitTransition()
                        : (dst ? st.AddTransition(dst) : null);
                    if (tr != null) CopyTransitionSettings(srcTr, tr);
                }
            }

            var origAny = src.anyStateTransitions;
            for (int t = 0; t < origAny.Length; t++)
            {
                var srcTr = origAny[t];
                if (!srcTr || !srcTr.destinationState) continue;
                var dst = stateMap.TryGetValue(srcTr.destinationState, out var mapped)
                    ? mapped : srcTr.destinationState;
                var tr = sm.AddAnyStateTransition(dst);
                if (tr != null) CopyTransitionSettings(srcTr, tr);
            }

            var subMachines = src.stateMachines;
            for (int i = 0; i < subMachines.Length; i++)
            {
                if (subMachines[i].stateMachine)
                    sm.AddStateMachine(CloneStateMachineRecursive(subMachines[i].stateMachine), subMachines[i].position);
            }
            return sm;
        }

        private static void CopyTransitionSettings(AnimatorStateTransition src, AnimatorStateTransition dst)
        {
            dst.hasExitTime = src.hasExitTime;
            dst.exitTime = src.exitTime;
            dst.hasFixedDuration = src.hasFixedDuration;
            dst.duration = src.duration;
            dst.offset = src.offset;
            dst.interruptionSource = src.interruptionSource;
            dst.orderedInterruption = src.orderedInterruption;
            dst.canTransitionToSelf = src.canTransitionToSelf;
            dst.mute = src.mute;
            dst.solo = src.solo;
            dst.conditions = src.conditions;
        }

        private static BlendTree CloneBlendTreeRecursive(BlendTree src)
        {
            var bt = UnityEngine.Object.Instantiate(src);
            bt.name = src.name;
            var children = bt.children;
            for (int i = 0; i < children.Length; i++)
            {
                if (children[i].motion is BlendTree sub)
                    children[i].motion = CloneBlendTreeRecursive(sub);
            }
            bt.children = children;
            return bt;
        }

        private static int RemoveEmptyLayers(AnimatorController controller)
        {
            var layers = controller.layers;
            if (layers == null || layers.Length <= 1) return 0;

            int removed = 0;
            // Remove from end to preserve indices; never remove Base Layer 0
            for (int i = layers.Length - 1; i >= 1; i--)
            {
                var layer = layers[i];
                if (layer.syncedLayerIndex >= 0 || layer.iKPass) continue;
                var sm = layer.stateMachine;
                if (!sm)
                {
                    controller.RemoveLayer(i);
                    removed++;
                    continue;
                }
                if (sm.stateMachines.Length > 0 || sm.behaviours.Length > 0) continue;
                if (sm.states.Length == 0)
                {
                    controller.RemoveLayer(i);
                    removed++;
                    continue;
                }
                if (sm.states.Length == 1)
                {
                    var st = sm.states[0].state;
                    if (st && st.motion == null && st.behaviours.Length == 0 &&
                        st.transitions.Length == 0 && sm.anyStateTransitions.Length == 0)
                    {
                        controller.RemoveLayer(i);
                        removed++;
                    }
                }
            }
            return removed;
        }

        private static int PruneUnreachableStates(AnimatorController controller)
        {
            int removed = 0;
            var layers = controller.layers;
            for (int i = 0; i < layers.Length; i++)
            {
                var sm = layers[i].stateMachine;
                if (!sm || sm.stateMachines.Length > 0) continue;
                if (sm.states.Length <= 1) continue;

                var reachable = new HashSet<AnimatorState>();
                var queue = new Queue<AnimatorState>();
                if (sm.defaultState)
                {
                    reachable.Add(sm.defaultState);
                    queue.Enqueue(sm.defaultState);
                }
                foreach (var tr in sm.anyStateTransitions)
                {
                    if (tr && tr.destinationState && reachable.Add(tr.destinationState))
                        queue.Enqueue(tr.destinationState);
                }
                foreach (var tr in sm.entryTransitions)
                {
                    if (tr && tr.destinationState && reachable.Add(tr.destinationState))
                        queue.Enqueue(tr.destinationState);
                }

                while (queue.Count > 0)
                {
                    var cur = queue.Dequeue();
                    foreach (var tr in cur.transitions)
                    {
                        if (tr && tr.destinationState && reachable.Add(tr.destinationState))
                            queue.Enqueue(tr.destinationState);
                    }
                }

                var toRemove = new List<AnimatorState>();
                foreach (var cs in sm.states)
                {
                    if (cs.state && !reachable.Contains(cs.state))
                        toRemove.Add(cs.state);
                }
                for (int r = 0; r < toRemove.Count; r++)
                {
                    sm.RemoveState(toRemove[r]);
                    removed++;
                }
            }
            return removed;
        }

        private sealed class ToggleLayerCandidate
        {
            public int LayerIndex;
            public string ParameterName;
            public AnimationClip OnClip;
            public bool WriteDefaults;
        }

        private static int MergeFloatToggleLayersToDirectBlendTree(AnimatorController controller)
        {
            var floatParams = new HashSet<string>(StringComparer.Ordinal);
            foreach (var p in controller.parameters)
                if (p.type == AnimatorControllerParameterType.Float) floatParams.Add(p.name);
            if (floatParams.Count == 0) return 0;

            var layers = controller.layers;
            var candidates = new List<ToggleLayerCandidate>();
            for (int i = 1; i < layers.Length; i++)
            {
                var layer = layers[i];
                if (layer.avatarMask != null || layer.syncedLayerIndex >= 0 || layer.iKPass) continue;
                if (layer.blendingMode != AnimatorLayerBlendingMode.Override) continue;
                if (layer.defaultWeight < 0.999f) continue;

                var sm = layer.stateMachine;
                if (!sm || sm.stateMachines.Length > 0 || sm.behaviours.Length > 0) continue;
                if (sm.anyStateTransitions.Length > 0 || sm.states.Length != 2) continue;

                var sOff = sm.defaultState;
                var sOn = sm.states[0].state == sOff ? sm.states[1].state : sm.states[0].state;
                if (!sOff || !sOn) continue;
                if (sOff.behaviours.Length > 0 || sOn.behaviours.Length > 0) continue;
                if (sOff.writeDefaultValues != sOn.writeDefaultValues) continue;
                if (sOff.motion != null) continue;
                var onClip = sOn.motion as AnimationClip;
                if (!onClip) continue;

                if (sOff.transitions.Length != 1 || sOn.transitions.Length != 1) continue;
                var tOn = sOff.transitions[0];
                var tOff = sOn.transitions[0];
                if (!tOn || !tOff || tOn.destinationState != sOn || tOff.destinationState != sOff) continue;
                if (tOn.hasExitTime || tOff.hasExitTime) continue;
                if (tOn.conditions.Length != 1 || tOff.conditions.Length != 1) continue;

                var cOn = tOn.conditions[0];
                var cOff = tOff.conditions[0];
                if (cOn.parameter != cOff.parameter || !floatParams.Contains(cOn.parameter)) continue;
                bool validFloatPair = cOn.mode == AnimatorConditionMode.Greater &&
                                      cOff.mode == AnimatorConditionMode.Less &&
                                      Math.Abs(cOn.threshold - cOff.threshold) <= 0.1f;
                if (!validFloatPair) continue;

                candidates.Add(new ToggleLayerCandidate
                {
                    LayerIndex = i,
                    ParameterName = cOn.parameter,
                    OnClip = onClip,
                    WriteDefaults = sOff.writeDefaultValues
                });
            }

            // Group by WriteDefaults so we never mix WD ON and WD OFF states
            int totalMerged = 0;
            foreach (var group in candidates.GroupBy(c => c.WriteDefaults))
            {
                var list = group.OrderByDescending(c => c.LayerIndex).ToList();
                if (list.Count < 2) continue;

                var dbt = new BlendTree
                {
                    name = "ADO_DirectBlendTree_Toggles",
                    blendType = BlendTreeType.Direct,
                    useAutomaticThresholds = false
                };
                var children = new ChildMotion[list.Count];
                for (int k = 0; k < list.Count; k++)
                {
                    var item = list[list.Count - 1 - k];
                    children[k] = new ChildMotion
                    {
                        motion = item.OnClip,
                        directBlendParameter = item.ParameterName,
                        timeScale = 1f
                    };
                }
                dbt.children = children;

                var newSm = new AnimatorStateMachine { name = "ADO_MergedToggles" };
                var state = newSm.AddState("DirectToggleTree");
                state.motion = dbt;
                state.writeDefaultValues = group.Key;
                newSm.defaultState = state;

                var newLayer = new AnimatorControllerLayer
                {
                    name = group.Key ? "ADO_DirectToggles_WDOn" : "ADO_DirectToggles_WDOff",
                    defaultWeight = 1f,
                    blendingMode = AnimatorLayerBlendingMode.Override,
                    stateMachine = newSm
                };

                // Remove merged source layers in descending index order
                for (int k = 0; k < list.Count; k++)
                    controller.RemoveLayer(list[k].LayerIndex);
                controller.AddLayer(newLayer);
                totalMerged += list.Count;
            }
            return totalMerged;
        }

        private static int PruneUnusedParameters(AnimatorController controller)
        {
            var used = new HashSet<string>(VrcBuiltInParameters, StringComparer.Ordinal);
            foreach (var layer in controller.layers)
                CollectUsedParameters(layer.stateMachine, used);

            int removed = 0;
            var parameters = controller.parameters;
            for (int i = parameters.Length - 1; i >= 0; i--)
            {
                if (!used.Contains(parameters[i].name))
                {
                    controller.RemoveParameter(i);
                    removed++;
                }
            }
            return removed;
        }

        private static void CollectUsedParameters(AnimatorStateMachine sm, HashSet<string> used)
        {
            if (!sm) return;
            foreach (var tr in sm.anyStateTransitions) CollectTransitionParams(tr, used);
            foreach (var tr in sm.entryTransitions) CollectTransitionParams(tr, used);
            CollectBehaviourParams(sm.behaviours, used);

            foreach (var cs in sm.states)
            {
                var st = cs.state;
                if (!st) continue;
                if (st.speedParameterActive && !string.IsNullOrEmpty(st.speedParameter)) used.Add(st.speedParameter);
                if (st.mirrorParameterActive && !string.IsNullOrEmpty(st.mirrorParameter)) used.Add(st.mirrorParameter);
                if (st.cycleOffsetParameterActive && !string.IsNullOrEmpty(st.cycleOffsetParameter)) used.Add(st.cycleOffsetParameter);
                if (st.timeParameterActive && !string.IsNullOrEmpty(st.timeParameter)) used.Add(st.timeParameter);
                foreach (var tr in st.transitions) CollectTransitionParams(tr, used);
                CollectBehaviourParams(st.behaviours, used);
                if (st.motion is BlendTree bt) CollectBlendTreeParams(bt, used);
            }

            foreach (var sub in sm.stateMachines)
                CollectUsedParameters(sub.stateMachine, used);
        }

        private static void CollectTransitionParams(AnimatorTransitionBase tr, HashSet<string> used)
        {
            if (!tr) return;
            foreach (var cond in tr.conditions)
                if (!string.IsNullOrEmpty(cond.parameter)) used.Add(cond.parameter);
        }

        private static void CollectBlendTreeParams(BlendTree bt, HashSet<string> used)
        {
            if (!bt) return;
            if (!string.IsNullOrEmpty(bt.blendParameter)) used.Add(bt.blendParameter);
            if (!string.IsNullOrEmpty(bt.blendParameterY)) used.Add(bt.blendParameterY);
            foreach (var ch in bt.children)
            {
                if (!string.IsNullOrEmpty(ch.directBlendParameter)) used.Add(ch.directBlendParameter);
                if (ch.motion is BlendTree sub) CollectBlendTreeParams(sub, used);
            }
        }

        private static void CollectBehaviourParams(StateMachineBehaviour[] behaviours, HashSet<string> used)
        {
            if (behaviours == null) return;
            for (int i = 0; i < behaviours.Length; i++)
            {
                var b = behaviours[i];
                if (!b) continue;
                try
                {
                    var so = new SerializedObject(b);
                    var it = so.GetIterator();
                    while (it.Next(true))
                    {
                        if (it.propertyType == SerializedPropertyType.String &&
                            !string.IsNullOrEmpty(it.stringValue) &&
                            (it.name == "name" || it.name == "source" || it.name.IndexOf("param", StringComparison.OrdinalIgnoreCase) >= 0))
                        {
                            used.Add(it.stringValue);
                        }
                    }
                }
                catch { }
            }
        }

        private static void CheckWriteDefaultsConsistency(AnimatorController controller,
            OptimizationReport report, AnimatorOptimizationResult result)
        {
            bool hasOn = false, hasOff = false;
            foreach (var layer in controller.layers)
                ScanWriteDefaults(layer.stateMachine, ref hasOn, ref hasOff);
            if (hasOn && hasOff)
            {
                result.WriteDefaultsMismatchDetected = true;
                report?.Add(OptimizationSeverity.Warning, "ANIMATOR_WRITE_DEFAULTS_MISMATCH", controller.name,
                    "Mixed Write Defaults (ON and OFF) detected across Animator states; review for VRChat expression stability.");
            }
        }

        private static void ScanWriteDefaults(AnimatorStateMachine sm, ref bool hasOn, ref bool hasOff)
        {
            if (!sm) return;
            foreach (var cs in sm.states)
            {
                if (!cs.state) continue;
                if (cs.state.writeDefaultValues) hasOn = true;
                else hasOff = true;
            }
            foreach (var sub in sm.stateMachines)
                ScanWriteDefaults(sub.stateMachine, ref hasOn, ref hasOff);
        }
    }
}
