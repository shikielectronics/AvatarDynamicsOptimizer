using System;
using System.Collections.Generic;
using System.Linq;
using SHIKI.AvatarOptimization.Safety;
using UnityEditor;
using UnityEngine;
using Object = UnityEngine.Object;

namespace SHIKI.AvatarOptimization
{
    internal static class HiddenObjectPruner
    {
        // コピーだけを対象とする。非表示はactiveInHierarchy=falseまたはRenderer.enabled=false。
        internal static void Run(GameObject root, OptimizationReport report, bool preserveBlendShapes = false)
        {
            if (!root) return;
            var graph = AvatarReferenceGraph.Build(root, true);
            var keep = new HashSet<GameObject>();
            var referenced = new HashSet<Object>();
            var scanned = new HashSet<Component>();
            var pending = new Queue<Component>();
            var seedRetained = new HashSet<Transform> { root.transform };
            var live = new HashSet<Transform>();
            Action<Transform> keepParents = t =>
            {
                while (t && (t == root.transform || t.IsChildOf(root.transform)))
                {
                    keep.Add(t.gameObject);
                    if (t == root.transform) break;
                    t = t.parent;
                }
            };
            Action<Transform> seedProtect = t =>
            {
                while (t && (t == root.transform || t.IsChildOf(root.transform)))
                {
                    seedRetained.Add(t);
                    if (t == root.transform) break;
                    t = t.parent;
                }
            };
            Action<Transform> policyKeep = t =>
            {
                while (t && (t == root.transform || t.IsChildOf(root.transform)))
                {
                    bool addedSeed = seedRetained.Add(t);
                    bool addedKeep = keep.Add(t.gameObject);
                    if (!addedSeed && !addedKeep) break;
                    if (t == root.transform) break;
                    t = t.parent;
                }
            };
            Action<Object> protect = obj =>
            {
                var go = obj as GameObject;
                if (obj is Component c) go = c.gameObject;
                if (!go || !(go == root || go.transform.IsChildOf(root.transform))) return;
                if (!referenced.Add(obj)) return;
                keepParents(go.transform);
                if (obj is GameObject)
                {
                    foreach (var component in go.GetComponents<Component>())
                    {
                        if (component && !(component is Transform))
                        { referenced.Add(component); pending.Enqueue(component); }
                    }
                }
                else if (obj is Component referred && !(referred is Transform))
                {
                    pending.Enqueue(referred);
                }
            };
            Action<Object> addLiveFromReference = obj =>
            {
                Transform t = obj as Transform;
                if (!t && obj is GameObject go) t = go.transform;
                if (!t && obj is Component component) t = component.transform;
                if (t && (t == root.transform || t.IsChildOf(root.transform))) live.Add(t);
            };

            PhysicsRetention.CollectProtectedContent(root, graph, true, true, preserveBlendShapes,
                seedRetained, live, seedProtect, policyKeep);

            keep.Add(root);
            if (preserveBlendShapes)
                foreach (var renderer in root.GetComponentsInChildren<Renderer>(true))
                {
                    var mesh = CoreAvatarAnalyzer.MeshOf(renderer);
                    if (!mesh || mesh.blendShapeCount == 0 || renderer.enabled && renderer.gameObject.activeInHierarchy)
                        continue;
                    keepParents(renderer.transform);
                    referenced.Add(renderer);
                    pending.Enqueue(renderer);
                    var filter = renderer.GetComponent<MeshFilter>();
                    if (filter) { referenced.Add(filter); pending.Enqueue(filter); }
                    report.Add(OptimizationSeverity.Info, "HIDDEN_BLENDSHAPE_KEPT", renderer.name,
                        "BlendShape保持設定がONのため、非表示Rendererと階層を削除せずコピーに保持します。");
                }
            foreach (var t in root.GetComponentsInChildren<Transform>(true))
            {
                if (!t.gameObject.activeInHierarchy) continue;
                keepParents(t);
                foreach (var c in t.GetComponents<Component>())
                {
                    if (!c || c is Transform) continue;
                    if (c is Renderer r && !r.enabled) continue;
                    if (c is MeshFilter && (!t.GetComponent<MeshRenderer>() || !t.GetComponent<MeshRenderer>().enabled)) continue;
                    if (c is Behaviour b && !b.enabled) continue;
                    pending.Enqueue(c);
                }
                var animator = t.GetComponent<Animator>();
                if (animator && animator.avatar && animator.avatar.isValid && animator.avatar.isHuman)
                    for (int b = 0; b < (int)HumanBodyBones.LastBone; b++) protect(animator.GetBoneTransform((HumanBodyBones)b));
            }
            while (pending.Count > 0)
            {
                var c = pending.Dequeue();
                if (!c || !scanned.Add(c)) continue;
                // Transformのm_Childrenを走査すると非表示の全子まで保護されるので走査しない。
                var so = new SerializedObject(c);
                var it = so.GetIterator();
                while (it.Next(true))
                {
                    if (it.propertyType != SerializedPropertyType.ObjectReference) continue;
                    if (it.propertyPath == "m_GameObject" || it.propertyPath == "m_Script") continue;
                    var value = it.objectReferenceValue;
                    protect(value);
                    addLiveFromReference(value);
                }
            }

            Action<Transform> physicsProtect = t =>
            {
                while (t && (t == root.transform || t.IsChildOf(root.transform)))
                {
                    seedRetained.Add(t);
                    keep.Add(t.gameObject);
                    if (t == root.transform) break;
                    t = t.parent;
                }
            };
            var protection = PhysicsRetention.ProtectLivePhysics(root, seedRetained, live, physicsProtect);
            if (protection.Unreadable)
            {
                PhysicsRetention.ReportScanSkipped(report, protection.FailureReason);
                return;
            }

            int removedRenderers = 0, removedObjects = 0, retained = 0;
            foreach (var r in root.GetComponentsInChildren<Renderer>(true))
            {
                if (!r) continue;
                bool visible = r.enabled && r.gameObject.activeInHierarchy;
                if (!HiddenRendererPolicy.IsRemoved(r, root, graph, true, preserveBlendShapes))
                {
                    if (!visible) retained++;
                    continue;
                }
                if (referenced.Contains(r)) { retained++; continue; }
                var go = r.gameObject;
                bool wasMesh = r is MeshRenderer;
                report.Add(OptimizationSeverity.Info, "HIDDEN_RENDERER_REMOVED", HierarchyId.Label(root.transform, r.transform),
                    $"軽量化コピーから削除: Renderer.enabled={r.enabled}, activeSelf={go.activeSelf}, activeInHierarchy={go.activeInHierarchy}");
                Object.DestroyImmediate(r);
                removedRenderers++;
                if (wasMesh && !go.GetComponent<MeshRenderer>())
                {
                    var filter = go.GetComponent<MeshFilter>();
                    if (filter && !referenced.Contains(filter)) Object.DestroyImmediate(filter);
                }
            }
            // 子孫に保護対象があれば、その祖先もkeepに含まれる。
            foreach (var t in root.GetComponentsInChildren<Transform>(true).Reverse())
            {
                if (!t || t == root.transform || t.gameObject.activeInHierarchy) continue;
                if (keep.Contains(t.gameObject))
                {
                    retained++;
                    continue;
                }
                if (graph.IsProtected(t.gameObject, ProtectionScope.GameObjectActive))
                {
                    retained++;
                    continue;
                }
                Object.DestroyImmediate(t.gameObject);
                removedObjects++;
            }
            report.Add(OptimizationSeverity.Info, "HIDDEN_REMOVED", "",
                $"非表示Renderer {removedRenderers}件、非表示GameObject/Transform {removedObjects}件をコピーから削除しました。参照保護による保持は{retained}件です。");
            if (removedObjects > 0)
                report.Add(OptimizationSeverity.Warning, "HIDDEN_ANIMATION_MAY_ENABLE_REMOVED", "",
                    "Inactive objects were removed. Animation may enable objects that the serialized-reference scan could not identify; review the copied avatar before export.");
            if (retained > 0)
                report.Add(OptimizationSeverity.Warning, "HIDDEN_REFERENCES_KEPT", "",
                    "スキン・Humanoid・コンポーネント参照または保護対象の祖先に必要な非表示要素を保持しました。アニメーションの文字列パスは保護判定の対象外です。");
        }
    }
}
