using System;
using System.Collections.Generic;
using System.Linq;
using UnityEditor;
using UnityEngine;

namespace SHIKI.AvatarOptimization
{
    /// <summary>1件の保護判定。BoneMergeOptimizer側で優先順(先に登记した理由が採用)に適用する。</summary>
    internal readonly struct BoneMergeProtection
    {
        internal Transform bone { get; }
        internal string reasonKey { get; }
        internal string reason { get; }
        internal BoneMergeProtection(Transform bone, string reasonKey, string reason)
        {
            this.bone = bone;
            this.reasonKey = reasonKey ?? string.Empty;
            this.reason = reason ?? string.Empty;
        }
    }

    /// <summary>BoneMergeUsageGraph.Analyze の集計結果。すべて読み取り専用の分類。</summary>
    internal sealed class BoneMergeUsageReport
    {
        // 統合(ウェイト移動)を止めるTransform。avatar-root → humanoid → renderer root →
        // 物理/Constraint → Animation → 実効参照の順で登记する。
        internal readonly List<BoneMergeProtection> protections = new List<BoneMergeProtection>();
        // Hierarchyから消してはいけないTransform(参照残存・Animationパスノード等)。ウェイト統合は許す。
        internal readonly HashSet<Transform> retainedTransforms = new HashSet<Transform>();
        // Animation・物理・Constraint・Humanoidで姿勢が動き得るTransform。
        // Pose検証の関節候補と、削除時の「驱动される子」判定に使う。
        internal readonly HashSet<Transform> motionDriven = new HashSet<Transform>();
        // 親subtree外のSourceを持つConstraintのdestination。静的Pose検査が再評価を
        // 再現できないため、親への統合を禁止する(BM4d)。livenessでは絞らない。
        internal readonly HashSet<Transform> constraintDrivenTargets = new HashSet<Transform>();
        // 実行され得るTransform以外のComponent(Collider/PhysBone/スクリプト等)を保持するTransform。
        // AAOの"Transformのみ"条件に相当し、ウェイト統合もしない。
        internal readonly HashSet<Transform> componentHosts = new HashSet<Transform>();
        // PhysBone root以下の全Transform(liveness不問)。VRM spring変換はchainの全子Transformを
        // 歩くため、無ウェイトでも削除してはいけない(PhysBoneAdapter.Split)。
        internal readonly HashSet<Transform> physicsSubtrees = new HashSet<Transform>();
        internal readonly List<string> notes = new List<string>();
    }

    /// <summary>
    /// Avatar OptimizerのTrace&amp;Optimize(GCComponentInfo + ConfigureMergeBone)を模した
    /// Transform単位の用途解析。統合を止める参照を実行時に実際に効いているものへ限定し、
    /// ・非アクティブGameObject/無効Behaviourからの参照
    /// ・BlendShape/material等、Transformを動かさないAnimation binding
    /// ・揺れないPhysBone(単一関節でendpoint無し)のchain
    /// による過剰保護を外す。アバター・Component・アセットは一切変更しない。
    /// </summary>
    internal static class BoneMergeUsageGraph
    {
        private sealed class AnimationSource
        {
            public AnimationClip clip;
            public readonly HashSet<Transform> roots = new HashSet<Transform>();
            public bool allowLeafNameFallback;
            // 参照元。live判定はアクティブ曲線を收集した後に確定する(AAOのentrypoint+Activeness相当)。
            public Component referrer;
            // MA MergeAnimatorはビルド合成のため配置先のアクティブに依存しない。
            public bool forceLive;
            public bool live;
        }

        private sealed class Ctx
        {
            public GameObject avatar;
            public OptimizationConfig options;
            public BoneMergeUsageReport report;
            public Transform[] allTransforms;
            public bool rootActive;
            // Stage Aで集めた有効化パス。liveness判定に使う。
            public readonly List<string> activenessPaths = new List<string>();
            public readonly List<string> enabledPaths = new List<string>();
            // 解決できた有効化曲線の対象。
            public readonly HashSet<Transform> activenessAnimated = new HashSet<Transform>();
            public readonly HashSet<Transform> enabledAnimated = new HashSet<Transform>();
        }

        internal static BoneMergeUsageReport Analyze(GameObject avatar, OptimizationConfig options)
        {
            if (!avatar) throw new ArgumentNullException(nameof(avatar));
            if (options == null) throw new ArgumentNullException(nameof(options));
            var ctx = new Ctx
            {
                avatar = avatar,
                options = options,
                report = new BoneMergeUsageReport(),
                allTransforms = avatar.GetComponentsInChildren<Transform>(true).Where(t => t).ToArray(),
                rootActive = avatar.transform != null && avatar.transform.gameObject.activeInHierarchy
            };
            var components = avatar.GetComponentsInChildren<Component>(true).Where(c => c).ToArray();

            ctx.Protect(ctx.avatar.transform, "avatar-root", "Avatar rootはスキンボーン統合から保護されています。");

            // VRM/UnityのHumanoid定義骨は統合するとリグ定義自体を壊すため常時保護する。
            foreach (var animator in components.OfType<Animator>())
            {
                if (!animator || !animator.isHuman) continue;
                for (int i = 0; i < (int)HumanBodyBones.LastBone; i++)
                {
                    Transform t = null;
                    try { t = animator.GetBoneTransform((HumanBodyBones)i); } catch { }
                    if (!t) continue;
                    ctx.Protect(t, "humanoid-bone", "Humanoid Avatarの定義骨です。");
                    ctx.report.motionDriven.Add(t);
                }
            }

            foreach (var skin in components.OfType<SkinnedMeshRenderer>())
            {
                if (skin && skin.rootBone)
                    ctx.Protect(skin.rootBone, "renderer-root-bone",
                        "SkinnedMeshRendererのrootBoneとして参照されているため保持します。");
            }

            // ---- Constraint destination保護(BM4d) ----
            // 親subtree外のSourceに驱动されるdestinationは、親へ統合するとConstraint再評価で
            // 変位する。静的Pose検査はこれを再現できないため、livenessに依らず統合を禁止する。
            // 先に登记して以降の保護理由より優先させる。
            foreach (var driven in BoneMergeConstraintMotion.CollectDrivenDestinations(avatar, components))
            {
                ctx.report.constraintDrivenTargets.Add(driven);
                ctx.report.motionDriven.Add(driven);
                ctx.Protect(driven, "constraint-driven-target",
                    "親のsubtree外をSourceとするConstraintの驱动先です。親へ統合すると変形するため保持します。");
            }

            // ---- Stage A: クリップ収集 + m_IsActive/enabledパスの收集(livenessで絞らず) ----
            var sources = new List<AnimationSource>();
            bool scanFailed = ctx.CollectAnimationSources(components, sources);
            // IsLiveが有効化曲線を見るため、物理ループの前にパス/対象を解決しlive判定を確定する。
            if (!scanFailed) ctx.GatherActivenessInfo(sources);
            foreach (var source in sources)
                source.live = source.forceLive || (!scanFailed && ctx.IsLive(source.referrer));

            // ---- Physics / Constraint / Spring ----
            foreach (var component in components)
            {
                if (component is Transform) continue;
                string type = component.GetType().FullName ?? component.GetType().Name;
                bool vrcPhysBone = component.GetType().Name == "VRCPhysBone";
                bool portablePhysBone = type == CorePhysicsConstants.PortableDynamicBoneFullName;
                if (vrcPhysBone || portablePhysBone)
                {
                    var physicsRoot = ResolvePhysicsRoot(component, portablePhysBone);
                    if (physicsRoot)
                        foreach (var t in physicsRoot.GetComponentsInChildren<Transform>(true))
                            ctx.report.physicsSubtrees.Add(t);
                }
                bool springBone = type == "UniVRM10.Vrm10Instance" ||
                                  (type.IndexOf("SpringBone", StringComparison.OrdinalIgnoreCase) >= 0 &&
                                   type.IndexOf("Collider", StringComparison.OrdinalIgnoreCase) < 0);
                bool constraint = type.IndexOf("Constraint", StringComparison.OrdinalIgnoreCase) >= 0;
                bool live = ctx.IsLive(component);
                // SRM/Animatorの配置Transformは姿勢を動かさないため"Transformのみ"条件から例外扱いする。
                // (AOはMergeBoneで削除しないだけ。ウェイト統合は変形を保持する。)
                if (live && !(component is SkinnedMeshRenderer) && !(component is Animator))
                    ctx.report.componentHosts.Add(component.transform);

                if (options.preservePhysicsBones && (vrcPhysBone || portablePhysBone))
                {
                    var root = ResolvePhysicsRoot(component, portablePhysBone);
                    var ignored = ResolvePhysicsIgnored(component, portablePhysBone);
                    if (!live)
                    {
                        // 無効なPhysBoneは姿勢を驱动しない。root以下も静的ボーンとして統合候補にできる。
                        // 参照が残るのでTransform削除だけ防ぐ。
                        if (root) ctx.report.retainedTransforms.Add(root);
                        foreach (var ignoredTransform in ignored) ctx.report.retainedTransforms.Add(ignoredTransform);
                        continue;
                    }
                    ctx.report.motionDriven.Add(component.transform);
                    if (!root)
                    {
                        ctx.Protect(component.transform, "physbone-root-unresolved",
                            "PhysBoneのrootを解決できないためComponent配置先を保護しました。");
                    }
                    else if (!PhysBoneIsOperating(component, root, ignored, portablePhysBone))
                    {
                        // AAOのIsOperatingPhysBone相当: 単一関節でendpointも無いPhysBoneは揺れないため
                        // chain保護をしない(配置先自体はcomponentHostsで保護される)。
                        ctx.report.notes.Add("PhysBone " + component.name +
                            " does not drive any chain joint; its hierarchy stays mergeable.");
                    }
                    else
                    {
                        ctx.ProtectPhysicsHierarchy(root, ignored);
                    }
                    continue;
                }
                if (options.preservePhysicsBones && springBone)
                {
                    ctx.Protect(component.transform, "spring-component-transform",
                        "VRM SpringBone Componentの配置Transformです。");
                    ctx.report.motionDriven.Add(component.transform);
                    if (live) ctx.ProtectSerializedSpringTransforms(component);
                    continue;
                }
                if (options.preserveConstraintBones && constraint)
                {
                    if (live)
                    {
                        ctx.report.motionDriven.Add(component.transform);
                        ctx.Protect(component.transform, "constraint-component-transform",
                            "Constraint Componentの配置Transformです。");
                        ctx.ScanSerializedTransforms(component, "constraint-reference",
                            "Constraintのsource/target参照です。", false);
                    }
                    continue;
                }
            }

            // ---- Stage B: Animation保護(実行され得る源のみ) ----
            if (scanFailed)
            {
                foreach (var t in ctx.allTransforms)
                {
                    ctx.Protect(t, "animation-scan-failed", "Animation参照の検査に失敗したため安全側に保持しました。");
                    ctx.report.retainedTransforms.Add(t);
                }
            }
            else if (options.preserveAnimatedBones)
            {
                var reportedFallbacks = new HashSet<string>();
                foreach (var source in sources)
                {
                    if (!source.clip || !source.live) continue;
                    try
                    {
                        ctx.ApplyAnimationBindings(source, reportedFallbacks);
                    }
                    catch (Exception e)
                    {
                        foreach (var t in ctx.allTransforms)
                        {
                            ctx.Protect(t, "animation-scan-failed", "Animation bindingの検査に失敗したため安全側に保持しました。");
                            ctx.report.retainedTransforms.Add(t);
                        }
                        ctx.report.notes.Add("Animation binding scan failed for " + source.clip.name +
                                  "; all avatar transforms were protected: " + e.Message);
                        break;
                    }
                }
            }

            // ---- 実効参照: 生きているComponentの参照だけ統合を止める ----
            // 無効GameObject/無効Behaviourからの参照先はretainedのみ(AAOのActiveness pruning相当)。
            foreach (var component in components)
            {
                if (component is Transform || component is Animator || component is SkinnedMeshRenderer) continue;
                string type = component.GetType().FullName ?? component.GetType().Name;
                if (options.preserveConstraintBones &&
                    type.IndexOf("Constraint", StringComparison.OrdinalIgnoreCase) >= 0) continue;
                bool live = ctx.IsLive(component);
                // PhysBoneのignoreTransformsは「影響を与えない」と明示された参照先。
                // chain保護の対象外なので、削除防止(retained)だけして統合は止めない。
                HashSet<Transform> retainOnly = null;
                if (live)
                {
                    bool portable = type == CorePhysicsConstants.PortableDynamicBoneFullName;
                    if (component.GetType().Name == "VRCPhysBone" || portable)
                        retainOnly = ResolvePhysicsIgnored(component, portable);
                }
                ctx.ScanSerializedTransforms(component, live ? "component-reference" : null,
                    "別Componentから実効的なserialized参照です。", false, retainOnly);
            }
            return ctx.report;
        }

        // ---- Ctx members ----

        private static void Protect(this Ctx ctx, Transform bone, string reasonKey, string reason)
        {
            if (!bone) return;
            if (!(bone == ctx.avatar.transform || bone.IsChildOf(ctx.avatar.transform))) return;
            ctx.report.protections.Add(new BoneMergeProtection(bone, reasonKey, reason));
        }

        // AAOのentrypoint+Activeness相当: 静的に死ぬComponentは実行時に何も驱动しない。
        private static bool IsLive(this Ctx ctx, Component component)
        {
            if (!component) return false;
            if (!ctx.rootActive) return true; // 解析不能時の安全側: 全てlive扱い。
            var go = component.gameObject;
            if (!go.activeInHierarchy)
            {
                foreach (var t in ctx.activenessAnimated)
                    if (t && (component.transform == t || component.transform.IsChildOf(t))) return true;
                if (ctx.PathCouldBeAnimated(component.transform, ctx.activenessPaths)) return true;
                return false;
            }
            if (component is Behaviour behaviour && !behaviour.enabled)
            {
                if (ctx.enabledAnimated.Contains(component.transform)) return true;
                if (ctx.PathCouldBeAnimated(component.transform, ctx.enabledPaths)) return true;
                return false;
            }
            return true;
        }

        // クリップの相対binding pathを階層名パス後方一致で照合する(基準root不明時の安全側マッチ)。
        private static bool PathCouldBeAnimated(this Ctx ctx, Transform transform, List<string> paths)
        {
            if (paths == null || paths.Count == 0) return false;
            var parts = new List<string>();
            for (var current = transform; current; current = current.parent) parts.Add(current.name ?? string.Empty);
            parts.Reverse();
            for (int depth = 1; depth <= parts.Count; depth++)
            {
                string ancestorPath = string.Join("/", parts.GetRange(0, depth));
                foreach (var p in paths)
                {
                    if (string.IsNullOrEmpty(p)) continue;
                    if (string.Equals(ancestorPath, p, StringComparison.Ordinal)) return true;
                    if (ancestorPath.EndsWith("/" + p, StringComparison.Ordinal)) return true;
                }
            }
            return false;
        }

        private static bool CollectAnimationSources(this Ctx ctx, Component[] components, List<AnimationSource> sources)
        {
            foreach (var component in components)
            {
                if (!component || component is Transform) continue;
                var source = new AnimationSource { referrer = component };
                if (component is Animator)
                {
                    source.roots.Add(ctx.avatar.transform);
                    source.roots.Add(component.transform);
                }
                else if (IsModularAvatarMergeAnimator(component))
                {
                    Transform mergeAnimatorRoot = ResolveModularAvatarMergeAnimatorRoot(
                        ctx.avatar, component, out bool rootCouldNotBeDetermined);
                    if (mergeAnimatorRoot) source.roots.Add(mergeAnimatorRoot);
                    source.allowLeafNameFallback = rootCouldNotBeDetermined;
                    // MAはビルド時にroot側へクリップを合成するため、配置先のアクティブに依存しない。
                    source.forceLive = true;
                }
                else
                {
                    source.roots.Add(ctx.avatar.transform);
                    if (component.transform != ctx.avatar.transform)
                        source.roots.Add(component.transform);
                }

                try
                {
                    var serialized = new SerializedObject(component);
                    var property = serialized.GetIterator();
                    while (property.Next(true))
                    {
                        if (property.propertyType != SerializedPropertyType.ObjectReference ||
                            property.propertyPath == "m_GameObject" || property.propertyPath == "m_Script") continue;
                        AddAnimationReference(property.objectReferenceValue, source, sources);
                    }
                    if (component is Animator animator && animator.runtimeAnimatorController)
                        AddAnimationReference(animator.runtimeAnimatorController, source, sources);
                }
                catch (Exception e)
                {
                    ctx.report.notes.Add("Animation reference scan failed on " + component.name +
                              "; all avatar transforms were protected: " + e.Message);
                    return true;
                }
            }
            return false;
        }

        private static void AddAnimationReference(UnityEngine.Object value, AnimationSource template,
            List<AnimationSource> sources)
        {
            if (value is RuntimeAnimatorController controller && controller)
            {
                if (controller is AnimatorOverrideController overrideController)
                {
                    var overrides = new List<KeyValuePair<AnimationClip, AnimationClip>>();
                    overrideController.GetOverrides(overrides);
                    foreach (var pair in overrides)
                    {
                        if (pair.Key) AddAnimationClip(pair.Key, template, sources);
                        if (pair.Value) AddAnimationClip(pair.Value, template, sources);
                    }
                }
                foreach (var clip in controller.animationClips ?? Array.Empty<AnimationClip>())
                    if (clip) AddAnimationClip(clip, template, sources);
            }
            else if (value is AnimationClip clip && clip)
            {
                AddAnimationClip(clip, template, sources);
            }
        }

        private static void AddAnimationClip(AnimationClip clip, AnimationSource template, List<AnimationSource> sources)
        {
            // 同一クリップでも解決基準(roots)が違えば別sourceとして保持する。
            var created = new AnimationSource
            {
                clip = clip,
                referrer = template.referrer,
                forceLive = template.forceLive,
                allowLeafNameFallback = template.allowLeafNameFallback
            };
            foreach (var root in template.roots)
                if (root) created.roots.Add(root);
            sources.Add(created);
        }

        // Stage A: m_IsActive/enabledのbindingを物理ループ前に解決し、liveness集合を作る。
        private static void GatherActivenessInfo(this Ctx ctx, List<AnimationSource> sources)
        {
            foreach (var source in sources)
            {
                if (!source.clip) continue;
                try
                {
                    foreach (var binding in AnimationUtility.GetCurveBindings(source.clip))
                        ctx.ClassifyActivenessBinding(source, binding);
                    foreach (var binding in AnimationUtility.GetObjectReferenceCurveBindings(source.clip))
                        ctx.ClassifyActivenessBinding(source, binding);
                }
                catch
                {
                    // 収集失敗のクリップはStage B側のtryで保護扱いになるためここでは何もしない。
                }
            }
        }

        private static void ClassifyActivenessBinding(this Ctx ctx, AnimationSource source, EditorCurveBinding binding)
        {
            bool activeness = IsActivenessCurve(binding);
            if (!activeness && !IsEnabledCurve(binding)) return;
            if (!string.IsNullOrEmpty(binding.path))
            {
                if (activeness) ctx.activenessPaths.Add(binding.path);
                else ctx.enabledPaths.Add(binding.path);
            }
            foreach (var basis in source.roots)
            {
                if (!basis) continue;
                var target = string.IsNullOrEmpty(binding.path) ? basis : basis.Find(binding.path);
                if (!target || !(target == ctx.avatar.transform || target.IsChildOf(ctx.avatar.transform))) continue;
                if (activeness) ctx.activenessAnimated.Add(target);
                else ctx.enabledAnimated.Add(target);
            }
        }

        private static bool IsActivenessCurve(EditorCurveBinding binding)
        {
            return binding.type == typeof(GameObject) && binding.propertyName == "m_IsActive";
        }

        private static bool IsEnabledCurve(EditorCurveBinding binding)
        {
            if (binding.type == null || binding.type == typeof(Transform) || binding.type == typeof(GameObject))
                return false;
            string name = binding.propertyName ?? string.Empty;
            return string.Equals(name, "m_Enabled", StringComparison.Ordinal) ||
                   string.Equals(name, "enabled", StringComparison.Ordinal);
        }

        private static void ApplyAnimationBindings(this Ctx ctx, AnimationSource source, HashSet<string> reportedFallbacks)
        {
            foreach (var binding in AnimationUtility.GetCurveBindings(source.clip))
                ctx.ApplyBinding(source, binding, reportedFallbacks);
            foreach (var binding in AnimationUtility.GetObjectReferenceCurveBindings(source.clip))
                ctx.ApplyBinding(source, binding, reportedFallbacks);
        }

        private static void ApplyBinding(this Ctx ctx, AnimationSource source, EditorCurveBinding binding,
            HashSet<string> reportedFallbacks)
        {
            if (binding.type == typeof(Animator) && IsHumanoidAnimatorBinding(binding)) return;
            string path = binding.path ?? string.Empty;
            bool transformCurve = binding.type == typeof(Transform);
            bool activenessCurve = IsActivenessCurve(binding);
            bool enabledCurve = IsEnabledCurve(binding);

            bool resolved = false;
            foreach (var basis in source.roots)
            {
                if (!basis) continue;
                var target = string.IsNullOrEmpty(path) ? basis : basis.Find(path);
                if (!target || !(target == ctx.avatar.transform || target.IsChildOf(ctx.avatar.transform))) continue;
                if (transformCurve)
                {
                    // Transformそのものを動かすbinding。ウェイト統合も不可(AAOのanimated除外と同じ)。
                    ctx.Protect(target, "animated-transform",
                        "Animation bindingがTransform自身を参照しています。");
                    ctx.report.motionDriven.Add(target);
                }
                else if (activenessCurve)
                {
                    ctx.activenessAnimated.Add(target);
                }
                else if (enabledCurve)
                {
                    ctx.enabledAnimated.Add(target);
                }
                // BlendShape/material/other型はTransform姿勢を動かさないため保護しない。
                // パス上のノードは削除でbindingが壊れないようretainedだけ強制する。
                ctx.RetainHierarchy(target);
                resolved = true;
            }
            if (resolved) return;

            string key = source.clip.name + "|" + path;
            if (!source.allowLeafNameFallback)
            {
                if (reportedFallbacks.Add(key))
                    ctx.report.notes.Add("Animation path '" + path + "' from " + source.clip.name +
                              " did not resolve under the avatar or animator roots; no transforms were protected.");
                return;
            }

            string leaf = string.IsNullOrEmpty(path) ? string.Empty : path.Split('/').Last();
            var matches = ctx.allTransforms.Where(t =>
                string.Equals(t.name, leaf, StringComparison.OrdinalIgnoreCase)).ToArray();
            if (matches.Length == 0)
            {
                if (reportedFallbacks.Add(key))
                    ctx.report.notes.Add("Animation path '" + path + "' from " + source.clip.name +
                              " could not be resolved because the MA Merge Animator root was unknown; no transforms were protected.");
                return;
            }

            foreach (var match in matches)
            {
                if (transformCurve)
                {
                    ctx.Protect(match, "animated-path-fallback", "解決できないAnimation pathと同名のTransformです。");
                    ctx.report.motionDriven.Add(match);
                }
                else if (activenessCurve)
                {
                    ctx.activenessAnimated.Add(match);
                }
                else
                {
                    ctx.RetainHierarchy(match);
                }
            }
            if (reportedFallbacks.Add(key))
                ctx.report.notes.Add("Animation path '" + path + "' from " + source.clip.name +
                          " did not resolve under its MA Merge Animator root; matching transform names were protected because the root was unknown.");
        }

        private static void RetainHierarchy(this Ctx ctx, Transform target)
        {
            for (var current = target; current &&
                 (current == ctx.avatar.transform || current.IsChildOf(ctx.avatar.transform)); current = current.parent)
                ctx.report.retainedTransforms.Add(current);
        }

        private static void ProtectPhysicsHierarchy(this Ctx ctx, Transform root, HashSet<Transform> ignored)
        {
            if (!root || (ignored != null && ignored.Contains(root))) return;
            ctx.Protect(root, "physbone-driven", "PhysBoneのroot以下でPhysBoneの影響を受ける階層です。");
            ctx.report.motionDriven.Add(root);
            for (int i = 0; i < root.childCount; i++)
                ctx.ProtectPhysicsHierarchy(root.GetChild(i), ignored);
        }

        // AAOのVRCPhysBoneInformation.IsOperatingPhysBone相当。
        // 無視されない子が残る関節があれば揺れる。単一関節でendpointも無ければ揺れない。
        private static bool PhysBoneIsOperating(Component component, Transform root,
            HashSet<Transform> ignored, bool portable)
        {
            if (!root) return true;
            int nodes = 0;
            CountChain(root, ignored, ref nodes);
            if (nodes > 1) return true;
            if (portable) return false;
            try
            {
                var so = new SerializedObject(component);
                var endpoint = so.FindProperty("endpointPosition");
                if (endpoint != null && endpoint.propertyType == SerializedPropertyType.Vector3)
                    return endpoint.vector3Value != Vector3.zero;
                // プロパティ形態が変わっているSDKは安全側でoperating扱い。
                return true;
            }
            catch
            {
                return true;
            }
        }

        private static void CountChain(Transform node, HashSet<Transform> ignored, ref int count)
        {
            count++;
            for (int i = 0; i < node.childCount; i++)
            {
                var child = node.GetChild(i);
                if (ignored != null && ignored.Contains(child)) continue;
                CountChain(child, ignored, ref count);
            }
        }

        private static Transform ResolvePhysicsRoot(Component component, bool portable)
        {
            try
            {
                var so = new SerializedObject(component);
                var p = so.FindProperty(portable ? "m_root" : "rootTransform");
                return p != null && p.objectReferenceValue is Transform t && t ? t : component.transform;
            }
            catch { return component ? component.transform : null; }
        }

        private static HashSet<Transform> ResolvePhysicsIgnored(Component component, bool portable)
        {
            var result = new HashSet<Transform>();
            try
            {
                var so = new SerializedObject(component);
                var p = so.FindProperty(portable ? "m_ignoreTransforms.m_value" : "ignoreTransforms");
                if (p == null || !p.isArray) return result;
                for (int i = 0; i < p.arraySize; i++)
                    if (p.GetArrayElementAtIndex(i).objectReferenceValue is Transform t && t) result.Add(t);
            }
            catch { }
            return result;
        }

        private static void ProtectSerializedSpringTransforms(this Ctx ctx, Component component)
        {
            try
            {
                var serialized = new SerializedObject(component);
                var p = serialized.GetIterator();
                // 配列・入れ子serializable内のbone参照も辿る。
                while (p.Next(true))
                {
                    if (p.propertyType != SerializedPropertyType.ObjectReference ||
                        p.propertyPath == "m_GameObject" || p.propertyPath == "m_Script") continue;
                    Transform t = GetReferencedTransform(p.objectReferenceValue);
                    if (!t) continue;
                    string key = ((p.propertyPath ?? "") + "/" + (p.name ?? "")).ToLowerInvariant();
                    bool rootReference = key.Contains("rootbone") || key.Contains("root_bone") ||
                                         key.Contains("rootbones") || key.EndsWith("/root", StringComparison.Ordinal) ||
                                         key.Contains("m_rootbones");
                    if (rootReference)
                    {
                        ctx.ProtectPhysicsHierarchy(t, null);
                    }
                    else
                    {
                        ctx.Protect(t, "spring-bone-reference", "VRM SpringBoneのbone/center/collider参照先です。");
                        ctx.report.retainedTransforms.Add(t);
                    }
                }
            }
            catch (Exception e)
            {
                foreach (var t in ctx.allTransforms) ctx.Protect(t, "spring-reference-scan-failed",
                    "VRM SpringBone参照を検査できないため全Transformを保護しました。");
                ctx.report.notes.Add("SpringBone reference scan failed on " + component.name +
                          "; all avatar transforms were protected: " + e.Message);
            }
        }

        // reasonKey=nullのときは統合は止めずretainedのみ(非live参照)。
        // retainOnly内の参照先も保護せずretainedのみ(PhysBoneのignoreTransforms等、
        // 「驱动しない」ことが明示されている参照)。
        private static void ScanSerializedTransforms(this Ctx ctx, Component component,
            string reasonKey, string reason, bool markMotion, ICollection<Transform> retainOnly = null)
        {
            try
            {
                var serialized = new SerializedObject(component);
                var p = serialized.GetIterator();
                while (p.Next(true))
                {
                    if (p.propertyType != SerializedPropertyType.ObjectReference ||
                        p.propertyPath == "m_GameObject" || p.propertyPath == "m_Script") continue;
                    Transform t = GetReferencedTransform(p.objectReferenceValue);
                    if (!t) continue;
                    // 自分のTransformへの参照(PhysBoneのrootTransform等)は「配置」そのもの。
                    // 統合可否はcomponentHosts側で"bone-host-component"として判定するため、
                    // ここで別理由の保護を先登録しない。
                    if (reasonKey != null && t == component.transform) continue;
                    if (reasonKey == null)
                    {
                        ctx.report.retainedTransforms.Add(t);
                    }
                    else if (retainOnly != null && retainOnly.Contains(t))
                    {
                        ctx.report.retainedTransforms.Add(t);
                    }
                    else
                    {
                        ctx.Protect(t, reasonKey, reason);
                    }
                    if (markMotion) ctx.report.motionDriven.Add(t);
                }
            }
            catch (Exception e)
            {
                if (reasonKey == null) return;
                foreach (var t in ctx.allTransforms) ctx.Protect(t, "component-reference-scan-failed",
                    "Component参照を検査できないため全Transformを保護しました。");
                ctx.report.notes.Add("Serialized component reference scan failed on " + component.name +
                          "; all avatar transforms were protected: " + e.Message);
            }
        }

        private static Transform GetReferencedTransform(UnityEngine.Object value)
        {
            if (value is Transform transform) return transform;
            if (value is GameObject gameObject) return gameObject.transform;
            if (value is Component component) return component.transform;
            return null;
        }

        // ---- MA MergeAnimator root ----

        internal static bool IsModularAvatarMergeAnimator(Component component)
        {
            // Modular Avatarへの直接依存を避けるため型名で判定する。
            return component && string.Equals(component.GetType().Name, "ModularAvatarMergeAnimator",
                StringComparison.Ordinal);
        }

        private static Transform ResolveModularAvatarMergeAnimatorRoot(GameObject avatar, Component component,
            out bool rootCouldNotBeDetermined)
        {
            rootCouldNotBeDetermined = false;
            Transform fallbackRoot = component ? component.transform : null;
            try
            {
                var serialized = new SerializedObject(component);
                var pathMode = serialized.FindProperty("pathMode");
                if (pathMode == null || pathMode.propertyType != SerializedPropertyType.Enum)
                {
                    rootCouldNotBeDetermined = true;
                    return fallbackRoot;
                }

                // Modular Avatar defines Relative = 0 and Absolute = 1.
                if (pathMode.enumValueIndex == 1) return avatar.transform;
                if (pathMode.enumValueIndex != 0)
                {
                    rootCouldNotBeDetermined = true;
                    return fallbackRoot;
                }

                var referencePathProperty = serialized.FindProperty("relativePathRoot.referencePath");
                if (referencePathProperty == null ||
                    referencePathProperty.propertyType != SerializedPropertyType.String)
                {
                    rootCouldNotBeDetermined = true;
                    return fallbackRoot;
                }

                string referencePath = referencePathProperty.stringValue;
                if (string.IsNullOrEmpty(referencePath)) return fallbackRoot;

                var targetObjectProperty = serialized.FindProperty("relativePathRoot.targetObject");
                if (targetObjectProperty != null &&
                    targetObjectProperty.propertyType == SerializedPropertyType.ObjectReference &&
                    targetObjectProperty.objectReferenceValue is GameObject targetObject &&
                    IsWithinAvatar(avatar.transform, targetObject.transform))
                    return targetObject.transform;

                if (string.Equals(referencePath, "$$$AVATAR_ROOT$$$", StringComparison.Ordinal))
                    return avatar.transform;

                Transform resolvedRoot = avatar.transform.Find(referencePath);
                if (IsWithinAvatar(avatar.transform, resolvedRoot)) return resolvedRoot;

                // Modular Avatar falls back to the merge component GameObject when its relative reference is missing.
                if (targetObjectProperty == null ||
                    targetObjectProperty.propertyType != SerializedPropertyType.ObjectReference)
                    rootCouldNotBeDetermined = true;
                return fallbackRoot;
            }
            catch
            {
                rootCouldNotBeDetermined = true;
                return fallbackRoot;
            }
        }

        private static bool IsWithinAvatar(Transform avatarRoot, Transform target)
        {
            return avatarRoot && target && (target == avatarRoot || target.IsChildOf(avatarRoot));
        }

        private static bool IsHumanoidAnimatorBinding(EditorCurveBinding binding)
        {
            string propertyName = binding.propertyName ?? string.Empty;
            if (MuscleNames.Contains(propertyName)) return true;
            return IsAnimatorRootCurve(propertyName, "RootT") ||
                   IsAnimatorRootCurve(propertyName, "RootQ") ||
                   IsAnimatorRootCurve(propertyName, "MotionT") ||
                   IsAnimatorRootCurve(propertyName, "MotionQ");
        }

        private static bool IsAnimatorRootCurve(string propertyName, string rootProperty)
        {
            return string.Equals(propertyName, rootProperty, StringComparison.Ordinal) ||
                   propertyName.StartsWith(rootProperty + ".", StringComparison.Ordinal);
        }

        private static readonly HashSet<string> MuscleNames =
            new HashSet<string>(HumanTrait.MuscleName ?? Array.Empty<string>(), StringComparer.Ordinal);

        /// <summary>
        /// AAOの Utils.ScaledEvenly 相当。localScale が均一か(反転は別判定)。
        /// 非一様Scaleの親へ姿勢を移すと子側で歪むため、削除判定で使う。
        /// </summary>
        internal static bool ScaledEvenly(Vector3 scale, float tolerance = 1e-4f)
        {
            return Mathf.Abs(scale.x - scale.y) <= tolerance &&
                   Mathf.Abs(scale.y - scale.z) <= tolerance;
        }

        /// <summary>
        /// AAOのidentityTransformチェック相当。単位Transformなら子をそのまま親へ上げられる。
        /// </summary>
        internal static bool IsIdentityLocal(Transform transform)
        {
            if (!transform) return true;
            return transform.localPosition.sqrMagnitude <= 1e-10f &&
                   Quaternion.Angle(transform.localRotation, Quaternion.identity) <= 0.001f &&
                   (transform.localScale - Vector3.one).sqrMagnitude <= 1e-10f;
        }
    }
}
