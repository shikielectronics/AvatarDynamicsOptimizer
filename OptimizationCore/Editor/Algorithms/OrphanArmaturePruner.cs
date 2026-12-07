using System;
using System.Collections.Generic;
using System.Linq;
using UnityEditor;
using UnityEngine;

namespace SHIKI.AvatarOptimization
{
    // 非表示メッシュの削除前に骨参照を記録し、最後にそのメッシュ専用だった骨だけを除去する。
    // 候補以外の階層、残存Skin、Humanoid、アニメーション、コンポーネント参照は優先して保持する。
    internal static class OrphanArmaturePruner
    {
        internal sealed class RemovedSkinCandidate
        {
            internal SkinnedMeshRenderer renderer;
            internal Transform[] bones;
        }

        internal static List<RemovedSkinCandidate> Capture(GameObject avatar)
        {
            return avatar.GetComponentsInChildren<SkinnedMeshRenderer>(true)
                .Where(s => s && s.sharedMesh)
                .Select(s => new RemovedSkinCandidate
                {
                    renderer = s,
                    bones = (s.bones ?? Array.Empty<Transform>()).Concat(new[] { s.rootBone })
                        .Where(t => t).Distinct().ToArray()
                }).ToList();
        }

        internal static void Run(GameObject avatar, List<RemovedSkinCandidate> before, OptimizationReport report)
        {
            if (!avatar || before == null || before.Count == 0) return;
            var candidates = new HashSet<Transform>();
            int deletedSkins = 0;
            foreach (var entry in before)
            {
                // BlendShape保護などで残ったRendererの骨は削除候補に含めない。
                if (entry.renderer) continue;
                deletedSkins++;
                foreach (var bone in entry.bones)
                    ForAncestors(avatar.transform, bone, t => candidates.Add(t));
            }
            candidates.Remove(avatar.transform);
            if (deletedSkins == 0 || candidates.Count == 0) return;

            var keep = new HashSet<Transform> { avatar.transform };
            Action<Transform> protect = t => ForAncestors(avatar.transform, t, p => keep.Add(p));
            var liveBones = new HashSet<Transform>();

            // 非表示でも残したSkinを含め、ボーンパレットとRootBoneを全て保護する。
            foreach (var skin in avatar.GetComponentsInChildren<SkinnedMeshRenderer>(true))
            {
                if (!skin) continue;
                protect(skin.transform);
                protect(skin.rootBone);
                if (skin.rootBone) liveBones.Add(skin.rootBone);
                foreach (var bone in skin.bones ?? Array.Empty<Transform>()) protect(bone);
                foreach (var bone in skin.bones ?? Array.Empty<Transform>()) if (bone) liveBones.Add(bone);
            }
            foreach (var animator in avatar.GetComponentsInChildren<Animator>(true))
            {
                if (!animator || !animator.isHuman) continue;
                for (int i = 0; i < (int)HumanBodyBones.LastBone; i++)
                {
                    try
                    {
                        var bone = animator.GetBoneTransform((HumanBodyBones)i);
                        protect(bone);
                        if (bone) liveBones.Add(bone);
                    }
                    catch { /* 未割当の任意骨はスキップする。 */ }
                }
            }
            // 削除したSkinだけの独立Armatureなら、パレットに列挙されない補助骨も候補にする。
            // 身体や別衣装のSkin/Humanoidを含む枝は広げず、明示された骨だけを調べる。
            foreach (var armature in candidates.Where(t => t && t.parent == avatar.transform).ToArray())
                if (!liveBones.Any(t => t && (t == armature || t.IsChildOf(armature))))
                    foreach (var child in armature.GetComponentsInChildren<Transform>(true)) candidates.Add(child);
            // 候補以外の子をぶら下げた親ボーンは枝ごと残す。
            foreach (var t in avatar.GetComponentsInChildren<Transform>(true))
                if (t && !candidates.Contains(t) && t.parent && candidates.Contains(t.parent)) protect(t.parent);

            var animations = new List<Tuple<Transform, AnimationClip>>();
            // 先に通常Componentの参照を走査し、子や外部参照が候補ボーンを保持するか確定する。
            // PhysBone参照を先に捨てると、後から子が候補親を保持してもPhysBoneのroot等が失われる。
            var components = avatar.GetComponentsInChildren<Component>(true)
                .Where(component => component)
                .OrderBy(component => candidates.Contains(component.transform) && IsDiscardablePhysics(component) ? 1 : 0)
                .ToArray();
            try
            {
                foreach (var component in components)
                {
                    if (!component || component is Transform) continue;
                    bool disposable = candidates.Contains(component.transform) && IsDiscardablePhysics(component) &&
                                     !keep.Contains(component.transform);
                    if (!disposable) protect(component.transform);
                    // 削除対象と一緒に消える物理コンポーネントの内部参照は保護不要。
                    if (disposable) continue;
                    var serialized = new SerializedObject(component);
                    var property = serialized.GetIterator();
                    while (property.Next(true))
                    {
                        if (property.propertyType != SerializedPropertyType.ObjectReference ||
                            property.propertyPath == "m_GameObject" || property.propertyPath == "m_Script") continue;
                        var obj = property.objectReferenceValue;
                        if (obj is Transform transform) protect(transform);
                        else if (obj is GameObject go) protect(go.transform);
                        else if (obj is Component referenced) protect(referenced.transform);
                        if (obj is RuntimeAnimatorController controller)
                        {
                            foreach (var clip in controller.animationClips ?? Array.Empty<AnimationClip>())
                                if (clip) animations.Add(Tuple.Create(component.transform, clip));
                        }
                        else if (obj is AnimationClip clip)
                            animations.Add(Tuple.Create(component.transform, clip));
                    }
                }
                foreach (var pair in animations.Distinct())
                {
                    foreach (var binding in AnimationUtility.GetCurveBindings(pair.Item2))
                        ProtectAnimatedPath(pair.Item1, binding.path, protect);
                    foreach (var binding in AnimationUtility.GetObjectReferenceCurveBindings(pair.Item2))
                        ProtectAnimatedPath(pair.Item1, binding.path, protect);
                }
            }
            catch (Exception e)
            {
                report.Add(OptimizationSeverity.Warning, "ORPHAN_ARMATURE_SCAN_SKIPPED", "",
                    "外部参照またはAnimationClipの検査に失敗したため、骨階層は削除しません: " + e.Message);
                return;
            }

            int removed = 0;
            foreach (var bone in candidates.Where(t => t).OrderByDescending(Depth).ToArray())
            {
                if (!bone || keep.Contains(bone) || bone.childCount != 0) continue;
                if (bone.GetComponents<Component>().Any(c => !c || !(c is Transform) && !IsDiscardablePhysics(c))) continue;
                string path = HierarchyId.Label(avatar.transform, bone);
                UnityEngine.Object.DestroyImmediate(bone.gameObject);
                removed++;
                report.Add(OptimizationSeverity.Info, "ORPHAN_ARMATURE_REMOVED", path,
                    "削除したSkinnedMesh専用の骨またはArmature枝を軽量化コピーから除去しました。");
            }
            report.Add(OptimizationSeverity.Info, "ORPHAN_ARMATURE_SUMMARY", "",
                $"削除したSkinnedMesh {deletedSkins}件から骨候補 {candidates.Count}件を追跡し、未参照の骨・Armature {removed}件を除去しました。" +
                $"保持 {candidates.Count - removed}件（残存Skin・Humanoid・アニメーション・コンポーネント参照・他の子階層）。" +
                " アセット外からの文字列パスや実行時生成の参照は静的解析の対象外です。");
        }

        private static bool IsDiscardablePhysics(Component component)
        {
            string name = component.GetType().FullName ?? component.GetType().Name;
            return component.GetType().Name == "VRCPhysBone" ||
                   component.GetType().Name == "VRCPhysBoneCollider" ||
                   name == CorePhysicsConstants.PortableDynamicBoneFullName;
        }

        private static void ProtectAnimatedPath(Transform origin, string path, Action<Transform> protect)
        {
            if (!origin) return;
            protect(string.IsNullOrEmpty(path) ? origin : origin.Find(path));
        }

        private static void ForAncestors(Transform root, Transform t, Action<Transform> visit)
        {
            for (var current = t; current && (current == root || current.IsChildOf(root)); current = current.parent)
            {
                visit(current);
                if (current == root) break;
            }
        }

        private static int Depth(Transform t)
        {
            int depth = 0;
            for (; t && t.parent; t = t.parent) depth++;
            return depth;
        }
    }
}
