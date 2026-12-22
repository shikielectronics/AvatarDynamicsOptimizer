using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using UnityEditor;
using UnityEngine;

namespace SHIKI.AvatarOptimization
{
    internal sealed class BoneMergePreview
    {
        internal int skinBones { get; private set; }
        internal int safeCandidates { get; private set; }
        internal int plannedMerges { get; private set; }
        internal int estimatedBones { get; private set; }
        internal IReadOnlyList<string> merges { get; private set; }
        internal IReadOnlyList<string> notes { get; private set; }
        internal IReadOnlyList<BoneMergePreviewEntry> skeleton { get; private set; }

        internal BoneMergePreview(int skinBones, int safeCandidates, int plannedMerges, int estimatedBones,
            IEnumerable<string> merges, IEnumerable<string> notes, IEnumerable<BoneMergePreviewEntry> skeleton)
        {
            this.skinBones = skinBones;
            this.safeCandidates = safeCandidates;
            this.plannedMerges = plannedMerges;
            this.estimatedBones = estimatedBones;
            this.merges = Array.AsReadOnly((merges ?? Enumerable.Empty<string>()).ToArray());
            this.notes = Array.AsReadOnly((notes ?? Enumerable.Empty<string>()).ToArray());
            this.skeleton = Array.AsReadOnly((skeleton ?? Enumerable.Empty<BoneMergePreviewEntry>()).ToArray());
        }
    }
    internal enum BoneMergePreviewState
    {
        Kept,
        Merge,
        Protected
    }
    internal sealed class BoneMergePreviewEntry
    {
        internal Transform bone { get; private set; }
        internal Transform parent { get; private set; }
        internal Transform mergeTarget { get; private set; }
        internal BoneMergePreviewState state { get; private set; }
        internal string reasonKey { get; private set; }
        internal string decisionKey { get; private set; }
        internal string reason { get; private set; }
        internal float estimatedMaxDisplacementMeters { get; private set; }

        internal BoneMergePreviewEntry(Transform bone, Transform parent, Transform mergeTarget,
            BoneMergePreviewState state, string reasonKey, string decisionKey, string reason,
            float estimatedMaxDisplacementMeters)
        {
            this.bone = bone;
            this.parent = parent;
            this.mergeTarget = mergeTarget;
            this.state = state;
            this.reasonKey = reasonKey ?? string.Empty;
            this.decisionKey = decisionKey ?? string.Empty;
            this.reason = reason ?? string.Empty;
            this.estimatedMaxDisplacementMeters = estimatedMaxDisplacementMeters;
        }
    }

    /// <summary>
    /// SkinnedMeshのウェイトを残存ボーンへ集約してスキン関節数を減らす。
    /// Humanoid・物理・Constraint・Animationは既定で保護し、元アセットは変更しない。
    /// </summary>
    internal static class BoneMergeOptimizer
    {
        private sealed class SkinInfo
        {
            public SkinnedMeshRenderer skin;
            public Mesh mesh;
            public Transform[] bones;
            public HashSet<Transform> palette;
            public Dictionary<Transform, int> index;
            public HashSet<Transform> weighted = new HashSet<Transform>();
            public Dictionary<Transform, List<int>> influencedVertices = new Dictionary<Transform, List<int>>();
            public Vector3[] vertices;
            public BoneWeight[] weights;
            public int vertexCount;
            // allowUnsafeBodyBoneMerge=falseのBody/Face rendererは主要ウェイト骨のみ保護する。
            public bool bodySkin;
        }

        private sealed class Candidate
        {
            public Transform bone;
            public Transform target;
            public float averageWeight;      // 全対象頂点に対するweight mass。旧UIとの互換指標。
            public float affectedMeanWeight; // 実際にこの骨を使う頂点だけの平均weight。
            public float coverage;           // 対象頂点のうち、この骨が影響する割合。
            public float maxWeight;          // 1頂点での最大weight。
            public float segmentLength;
            public int targetHops;
            public int depth;
            public bool helperName;
            public float riskScore;
            public float maxDeformationError;
            public string worstPose;
            public bool weighted;
            public bool exactEquivalent;
            public List<SkinInfo> skins = new List<SkinInfo>();
        }

        private sealed class BoneDecision
        {
            public BoneMergePreviewState state;
            public Transform target;
            public string reasonKey;
            public string reason;
            public float maxDeformationError;
        }

        // 1つの検査姿勢。関節のlocalRotationへ後掛けする回転(BenchのApplyPoseと同じ意味)。
        private sealed class DeformationPose
        {
            public string name;
            public Transform[] joints = Array.Empty<Transform>();
            public Quaternion[] deltas = Array.Empty<Quaternion>();
            public HashSet<Transform> jointAncestors = new HashSet<Transform>();
            public readonly Dictionary<Transform, Matrix4x4> jointWorld = new Dictionary<Transform, Matrix4x4>();
            public readonly Dictionary<Transform, Matrix4x4> boneWorld = new Dictionary<Transform, Matrix4x4>();
        }

        // BuildPlan中に1度だけ作る姿勢集合。Benchの76姿勢ファミリとrestを共有する。
        private sealed class DeformationPoseContext
        {
            public readonly List<DeformationPose> poses = new List<DeformationPose>();
            public bool humanoidPosesAvailable;
        }

        private const float MaximumMergeDeformationMeters = 0.001f;
        // 静的に変形等価と証明できた候補も、実装ミス検出用にrest+代表姿勢だけで再確認する。
        private const int ExactEquivalentPoseCheckLimit = 6;
        private const int ExactEquivalentVertexSampleLimit = 128;

        internal static BoneMergePreview Preview(GameObject avatar, OptimizationConfig options)
        {
            if (!avatar) throw new ArgumentNullException(nameof(avatar));
            if (options == null) throw new ArgumentNullException(nameof(options));
            var plan = BuildPlan(avatar, options, null);
            return ToPreview(plan, avatar);
        }

        internal static void Run(GameObject avatar, OptimizationConfig options, OptimizationReport report)
        {
            if (!avatar || options == null || report == null || options.boneMergeMode == BoneMergeMode.Keep) return;
            if (!PhysicsRetention.TryCheckReadable(avatar, report, out _)) return;
            Validate(options);
            var plan = BuildPlan(avatar, options, report);
            var applied = new HashSet<Transform>();
            if (plan.selected.Count == 0)
            {
                report.Add(OptimizationSeverity.Info, "BONE_MERGE_NONE", "",
                    $"ボーン統合候補を安全条件内で選べませんでした。スキンボーン {plan.skinBoneCount} / 候補 {plan.candidates.Count} / 保護 {plan.protectedBones.Count}。" +
                    $"主な保持理由: {DecisionSummary(plan, 6)}。Humanoid・揺れ物・Constraint・Animation等は保護されます。");
            }
            else
            {
                foreach (var info in plan.skins)
                    ApplyToSkin(info, plan.selected, report, applied);
                // Runが実際にウェイトを移した骨だけを報告する(計画と実行の一致をベンチで検証可能にする)。
                foreach (var pair in plan.selected.OrderBy(x => StableHierarchyKey(avatar, x.Key), StringComparer.Ordinal))
                {
                    if (!pair.Key || !applied.Contains(pair.Key)) continue;
                    report.Add(OptimizationSeverity.Info, "BONE_MERGE_APPLIED", Path(avatar, pair.Key),
                        $"{pair.Key.name} → {pair.Value.name} へウェイト統合を実行しました。");
                }
                if (applied.Count != plan.selected.Count)
                    report.Add(OptimizationSeverity.Warning, "BONE_MERGE_PLAN_MISMATCH", "",
                        $"計画 {plan.selected.Count} 関節に対して実行は {applied.Count} 関節でした。差分はSkin状態の検査漏れです。");
            }

            // スキン参照を書き換えた後、安全に消せるTransformだけHierarchyから除去する。
            int removedTransforms = 0, removedEmptyTransforms = 0;
            if (options.removeMergedBoneTransforms)
            {
                var selected = new HashSet<Transform>(plan.selected.Keys.Where(t => t));
                var externalReferences = CollectExternalReferences(avatar);
                foreach (var bone in selected.OrderByDescending(Depth)
                             .ThenBy(t => StableHierarchyKey(avatar, t), StringComparer.Ordinal).ToArray())
                {
                    if (!bone || bone == avatar.transform) continue;
                    var target = plan.selected[bone];
                    if (!target) continue;
                    if (plan.retainedTransforms.Contains(bone))
                    {
                        report.Add(OptimizationSeverity.Info, "BONE_MERGE_TRANSFORM_KEPT", Path(avatar, bone),
                            "スキンウェイトは統合しましたが、アニメーション・物理・参照先の階層を保つためTransformを保持しました。");
                        continue;
                    }
                    if (bone.GetComponents<Component>().Any(c => c && !(c is Transform)))
                    {
                        report.Add(OptimizationSeverity.Info, "BONE_MERGE_TRANSFORM_KEPT", Path(avatar, bone),
                            "スキンウェイトは統合しましたが、コンポーネントが付いているためTransformは保持しました。");
                        continue;
                    }
                    if (externalReferences.Contains(bone))
                    {
                        report.Add(OptimizationSeverity.Info, "BONE_MERGE_TRANSFORM_KEPT", Path(avatar, bone),
                            "スキンウェイトは統合しましたが、他コンポーネントから参照されているためTransformは保持しました。");
                        continue;
                    }
                    var parent = bone.parent;
                    if (!parent) continue;
                    var children = new List<Transform>();
                    for (int i = 0; i < bone.childCount; i++) children.Add(bone.GetChild(i));
                    if(children.Any(child=>!CanReparentWithoutShear(parent,child))){
                        report.Add(OptimizationSeverity.Info,"BONE_MERGE_TRANSFORM_KEPT",Path(avatar,bone),"非一様Scaleによる歪みを避けるためTransformを保持しました。ウェイト統合のみ実施します。");continue;
                    }
                    // AAOのidentityTransform/children-animated相当: 非単位Transformを消すと
                    // Animation・物理驱动の子の回転基準が崩れるため、階層ごと残す(ウェイト統合は実施済み)。
                    if (!BoneMergeUsageGraph.IsIdentityLocal(bone) &&
                        children.Any(child => plan.motionDriven.Contains(child)))
                    {
                        report.Add(OptimizationSeverity.Info, "BONE_MERGE_TRANSFORM_KEPT", Path(avatar, bone),
                            "直接子がAnimation・物理で驱动されるため、非単位Transformの削除は見送りました。ウェイト統合のみ実施しています。");
                        continue;
                    }
                    // 枝保持オプション: 子枝が残る分岐骨は階層構造だけを維持する(ウェイトは統合済み)。
                    if (options.preserveBranchingBones && HasMultipleWeightedBranches(bone, plan.weightedSkinBones))
                    {
                        report.Add(OptimizationSeverity.Info, "BONE_MERGE_TRANSFORM_KEPT", Path(avatar, bone),
                            "複数のウェイト付き子枝が残るため、分岐構造を維持してTransformを保持しました。ウェイト統合のみ実施しています。");
                        continue;
                    }
                    // 階層ID(sibling index path)安定性: Rendererを subtree に持つ骨を消すと
                    // 比較・再有効化用のIDがずれるため、純粋なボーン枝だけ削除する。
                    if (bone.GetComponentInChildren<Renderer>(true))
                    {
                        report.Add(OptimizationSeverity.Info, "BONE_MERGE_TRANSFORM_KEPT", Path(avatar, bone),
                            "配下にRendererを含むため、階層IDの安定を保つ目的でTransformを保持しました。ウェイト統合のみ実施しています。");
                        continue;
                    }
                    // 兄弟の削除で後の子のindexが変わるとRendererのパスIDが崩れるため、末尾の子だけ削除する。
                    if (parent.GetChild(parent.childCount - 1) != bone)
                    {
                        report.Add(OptimizationSeverity.Info, "BONE_MERGE_TRANSFORM_KEPT", Path(avatar, bone),
                            "同じ親に後続の兄弟が残るため、階層IDの安定を保つ目的でTransformを保持しました。ウェイト統合のみ実施しています。");
                        continue;
                    }
                    foreach (var child in children) child.SetParent(parent, true);
                    string label = Path(avatar, bone);
                    UnityEngine.Object.DestroyImmediate(bone.gameObject);
                    removedTransforms++;
                    report.Add(OptimizationSeverity.Info, "BONE_MERGE_TRANSFORM_REMOVED", label,
                        "統合後に参照がなく安全な補助ボーンTransformを削除しました。子はワールド姿勢を保って親へ付け替えています。");
                }
                removedEmptyTransforms = RemoveUnreferencedEmptyTransforms(avatar, plan, externalReferences, report);
            }

            if (plan.selected.Count > 0 || removedTransforms + removedEmptyTransforms > 0)
            {
                int remainingSkinBones = avatar.GetComponentsInChildren<SkinnedMeshRenderer>(true)
                    .Where(skin => skin && skin.bones != null).SelectMany(skin => skin.bones).Where(bone => bone).Distinct().Count();
                report.Add(OptimizationSeverity.Info, "BONE_MERGE_SUMMARY", "",
                    $"スキンボーン {plan.skinBoneCount} → {remainingSkinBones}。計画 {plan.selected.Count} / 実行 {applied.Count} 関節をウェイト統合しました。" +
                    $"Transform削除: 統合済み {removedTransforms} + 未参照の空 {removedEmptyTransforms}。" +
                    "Humanoid・揺れ物・Constraint・Animation等の保護対象は変更しません。");
            }
            report.Add(OptimizationSeverity.Info, "BONE_MERGE_NON_DESTRUCTIVE", "",
                "BoneMergeは作業コピー上のMesh/SkinnedMeshRendererのみを変更し、元Prefab・元アセットには書き込みません。");
        }

        // AAOのSweepComponentsOrGameObjects相当: ウェイト・Component・参照がない空の葉Transformを、
        // PhysBone chain外でのみ削除する。spring変換(PhysBoneAdapter.Split)はchainの全子Transformを
        // 歩くため、無ウェイトのPhysBone chain骨は削除しない。
        private static int RemoveUnreferencedEmptyTransforms(GameObject avatar, Plan plan,
            HashSet<Transform> externalReferences, OptimizationReport report)
        {
            var palette = new HashSet<Transform>();
            foreach (var skin in avatar.GetComponentsInChildren<SkinnedMeshRenderer>(true))
            {
                if (!skin) continue;
                foreach (var bone in skin.bones ?? Array.Empty<Transform>()) if (bone) palette.Add(bone);
                if (skin.rootBone) palette.Add(skin.rootBone);
            }
            int removed = 0;
            bool removedAny;
            do
            {
                removedAny = false;
                foreach (var bone in avatar.GetComponentsInChildren<Transform>(true)
                             .Where(t => t && t != avatar.transform && t.childCount == 0)
                             .OrderByDescending(Depth)
                             .ThenBy(t => StableHierarchyKey(avatar, t), StringComparer.Ordinal).ToArray())
                {
                    if (!bone || bone.childCount != 0) continue;
                    if (palette.Contains(bone) || plan.protectedBones.Contains(bone) ||
                        plan.retainedTransforms.Contains(bone) || plan.motionDriven.Contains(bone) ||
                        plan.componentHosts.Contains(bone) || plan.physicsSubtrees.Contains(bone) ||
                        externalReferences.Contains(bone)) continue;
                    if (bone.GetComponents<Component>().Any(c => c && !(c is Transform))) continue;
                    var parent = bone.parent;
                    // 末尾以外の子を消すと兄弟のsiblingIndexパスIDがずれるため、末尾の子だけ削除する。
                    if (!parent || parent.GetChild(parent.childCount - 1) != bone) continue;
                    var label = Path(avatar, bone);
                    UnityEngine.Object.DestroyImmediate(bone.gameObject);
                    report.Add(OptimizationSeverity.Info, "BONE_MERGE_EMPTY_REMOVED", label,
                        "スキンウェイト・Component・参照がない空の葉Transformを削除しました(PhysBone chain外)。");
                    removed++;
                    removedAny = true;
                }
            } while (removedAny);
            return removed;
        }

        internal static void Validate(OptimizationConfig options)
        {
            if (options.boneRemainingRatio < 0.1f || options.boneRemainingRatio > 1f ||
                float.IsNaN(options.boneRemainingRatio) || float.IsInfinity(options.boneRemainingRatio))
                throw new ArgumentOutOfRangeException(nameof(options.boneRemainingRatio), "ボーン残存比率は0.1〜1にしてください。");
            if (options.boneAutoMaxAverageWeight < 0.001f || options.boneAutoMaxAverageWeight > 0.5f ||
                float.IsNaN(options.boneAutoMaxAverageWeight) || float.IsInfinity(options.boneAutoMaxAverageWeight))
                throw new ArgumentOutOfRangeException(nameof(options.boneAutoMaxAverageWeight), "Autoの平均ウェイト閾値は0.001〜0.5にしてください。");
        }

        private sealed class Plan
        {
            public GameObject avatar;
            public DeformationPoseContext poseContext;
            public List<SkinInfo> skins = new List<SkinInfo>();
            public List<Candidate> candidates = new List<Candidate>();
            public Dictionary<Transform, Transform> selected = new Dictionary<Transform, Transform>();
            public Dictionary<Transform, BoneDecision> decisions = new Dictionary<Transform, BoneDecision>();
            public int skinBoneCount;
            public int remainingBoneCount;
            public HashSet<Transform> allSkinBones = new HashSet<Transform>();
            public HashSet<Transform> protectedBones = new HashSet<Transform>();
            public HashSet<Transform> retainedTransforms = new HashSet<Transform>();
            // 実行中のAnimation/物理/Constraintで姿勢が動き得るTransform(Pose検査と削除判定用)。
            public HashSet<Transform> motionDriven = new HashSet<Transform>();
            // 親subtree外のSourceに驱动されるConstraint destination(BM4dの統合禁止判定用)。
            public HashSet<Transform> constraintDrivenTargets = new HashSet<Transform>();
            // PhysBone/Collider/MA等、Transform以外のComponentを配置するTransform(AAOの"Transformのみ")。
            public HashSet<Transform> componentHosts = new HashSet<Transform>();
            // PhysBone root以下の全Transform。spring変換がchain全体を必要とするため削除対象外。
            public HashSet<Transform> physicsSubtrees = new HashSet<Transform>();
            // いずれかの有効Skinでウェイトを持つ骨(枝保持の削除判定用)。
            public HashSet<Transform> weightedSkinBones = new HashSet<Transform>();
            // 読み取り可能なSkinごとのpalette所属。候補ごとの全Skin走査を避ける。
            public Dictionary<Transform, List<SkinInfo>> paletteSkins = new Dictionary<Transform, List<SkinInfo>>();
            public string limitSummary;
            public List<string> notes = new List<string>();
        }

        // allowUnsafeBodyBoneMerge=false時、Body/Faceメッシュでこの最大ウェイト以上を持つ骨だけ保護する。
        // 薄い寄与の補助骨はpose検証を通れば統合できる(AAO相当)。
        private const float BodyPrimaryWeightThreshold = 0.25f;

        private sealed class BonePlanStageState
        {
            internal Plan Plan;
        }

        private static Plan BuildPlan(GameObject avatar, OptimizationConfig options, OptimizationReport report)
        {
            var state = new BonePlanStageState();
            foreach (bool _ in BuildPlanStaged(avatar, options, report, CancellationToken.None, state)) { }
            return state.Plan;
        }

        // Cooperative version of BuildPlan. The ordering and every decision stay identical to the
        // synchronous path; it only yields between bounded chunks of skins, vertices and bones.
        private static IEnumerable<bool> BuildPlanStaged(GameObject avatar, OptimizationConfig options,
            OptimizationReport report, CancellationToken token, BonePlanStageState state)
        {
            if (token.IsCancellationRequested) throw new OperationCanceledException(token);
            Validate(options);            Validate(options);
            var plan = new Plan { avatar = avatar };
            // AAOのGCComponentInfo相当の用途解析。優先順の保護・保持・駆動集合をまとめて得る。
            var usage = BoneMergeUsageGraph.Analyze(avatar, options);
            foreach (var protection in usage.protections)
                MarkProtected(plan, protection.bone, protection.reasonKey, protection.reason);
            foreach (var retained in usage.retainedTransforms) plan.retainedTransforms.Add(retained);
            plan.motionDriven = usage.motionDriven;
            plan.constraintDrivenTargets = usage.constraintDrivenTargets;
            plan.componentHosts = usage.componentHosts;
            plan.physicsSubtrees = usage.physicsSubtrees;
            plan.notes.AddRange(usage.notes);
            yield return true;
            var protectedBones = plan.protectedBones;
            var weightSums = new Dictionary<Transform, float>();
            var vertexSums = new Dictionary<Transform, int>();
            var maxWeights = new Dictionary<Transform, float>();
            var bodyMaxWeights = new Dictionary<Transform, float>();
            var usedBy = new Dictionary<Transform, HashSet<SkinInfo>>();
            var allSkinBones = new HashSet<Transform>();

            foreach (var skin in avatar.GetComponentsInChildren<SkinnedMeshRenderer>(true))
            {
                if (!skin || !skin.sharedMesh) continue;
                var mesh = skin.sharedMesh;
                var bones = skin.bones ?? Array.Empty<Transform>();
                // 非表示・無効RendererでもMeshが読めるならウェイト統合は安全に適用できる
                // (後から表示切されても変形は保持される)。AOのMergeBoneと同じ扱い。
                if (!mesh.isReadable || mesh.boneWeights == null || mesh.boneWeights.Length != mesh.vertexCount || bones.Length != mesh.bindposes.Length)
                {
                    foreach (var bone in bones) MarkProtected(plan, bone, "unreadable-skin", "MeshまたはSkin情報を安全に評価できないため保持しました。");
                    plan.notes.Add($"{skin.name}: Read/WriteまたはSkin情報が不十分なため、このRendererの骨を保護しました。");
                    continue;
                }
                if(bones.Where(b=>b).Distinct().Count()!=bones.Count(b=>b)){
                    foreach (var bone in bones) MarkProtected(plan, bone, "duplicate-palette-transform", "同じTransformが複数のSkin枠で使われているため保持しました。");
                    plan.notes.Add(skin.name+": 同じTransformの複数スキン枠を検出したため、このRendererの骨を保護しました。");continue;
                }
                var counts = mesh.GetBonesPerVertex();
                bool tooManyWeights;
                try { tooManyWeights = counts.Any(x => x > 4); }
                finally { if (counts.IsCreated) counts.Dispose(); }
                if (tooManyWeights)
                {
                    foreach (var bone in bones) MarkProtected(plan, bone, "more-than-four-weights", "4本を超える頂点ウェイトを安全に再構成できないため保持しました。");
                    plan.notes.Add($"{skin.name}: 5ウェイト以上の頂点があるため、このRendererの骨を保護しました。");
                    continue;
                }
                var info = new SkinInfo
                {
                    skin = skin,
                    mesh = mesh,
                    bones = bones,
                    palette = new HashSet<Transform>(bones.Where(b => b)),
                    index = bones.Select((b, i) => new { b, i }).Where(x => x.b)
                        .GroupBy(x => x.b).ToDictionary(g => g.Key, g => g.First().i),
                    vertices = mesh.vertices,
                    weights = mesh.boneWeights,
                    vertexCount = mesh.vertexCount,
                    bodySkin = !options.allowUnsafeBodyBoneMerge && LooksLikeBodyRenderer(skin)
                };
                plan.skins.Add(info);
                foreach (var b in bones)
                {
                    if (!b) continue;
                    allSkinBones.Add(b);
                    if (!plan.paletteSkins.TryGetValue(b, out var owners))
                        plan.paletteSkins[b] = owners = new List<SkinInfo>();
                    owners.Add(info);
                }

                var weights = info.weights;
                for (int v = 0; v < weights.Length; v++)
                {
                    if ((v & 4095) == 0) { if (token.IsCancellationRequested) throw new OperationCanceledException(token); yield return true; }
                    var w = weights[v];
                    AddWeight(info, bones, v, w.boneIndex0, w.weight0, weightSums, vertexSums, maxWeights, usedBy, bodyMaxWeights);
                    AddWeight(info, bones, v, w.boneIndex1, w.weight1, weightSums, vertexSums, maxWeights, usedBy, bodyMaxWeights);
                    AddWeight(info, bones, v, w.boneIndex2, w.weight2, weightSums, vertexSums, maxWeights, usedBy, bodyMaxWeights);
                    AddWeight(info, bones, v, w.boneIndex3, w.weight3, weightSums, vertexSums, maxWeights, usedBy, bodyMaxWeights);
                }
                if (info.bodySkin)
                    plan.notes.Add($"{skin.name}: Body/Face rendererの主要ウェイト骨(1頂点で0.25以上)は既定の安全設定で保護します。");
                yield return true;
            }
            // Body保護はパレット全体ではなく、Bodyメッシュで実効的な変形担当を持つ骨に限定する。
            if (!options.allowUnsafeBodyBoneMerge)
            {
                foreach (var pair in bodyMaxWeights)
                {
                    if (pair.Value < BodyPrimaryWeightThreshold) continue;
                    MarkProtected(plan, pair.Key, "body-renderer",
                        $"Body/Faceメッシュで最大ウェイト {pair.Value:F2} を担うため既定の安全設定で保護しました。" +
                        "(allowUnsafeBodyBoneMergeで解除できます)");
                }
            }

            plan.skinBoneCount = allSkinBones.Count;
            plan.remainingBoneCount = plan.skinBoneCount;
            plan.allSkinBones = allSkinBones;
            plan.protectedBones = protectedBones;
            yield return true;
            foreach (var bone in allSkinBones)
            {
                if (plan.decisions.ContainsKey(bone)) continue;
                SetDecision(plan, bone, BoneMergePreviewState.Kept,
                    null, options.boneMergeMode == BoneMergeMode.Keep ? "merge-mode-keep" : "not-evaluated",
                    options.boneMergeMode == BoneMergeMode.Keep ? "Keepモードのため変更しません。" : "候補条件の評価待ちです。");
            }
            var manual = new HashSet<Transform>();
            if(options.boneMergeMode==BoneMergeMode.SelectedToParent){
                foreach(string path in options.selectedBoneMergePaths ?? new List<string>()){
                    var matches=avatar.GetComponentsInChildren<Transform>(true).Where(t=>Path(avatar,t)==path).ToArray();
                    if(matches.Length!=1){plan.notes.Add(path+": 対象がないか同名パスが重複しているため除外しました。");continue;}
                    var t=matches[0];
                    if(protectedBones.Contains(t) || !allSkinBones.Contains(t)){
                        RejectDecision(plan, t, "manual-selection-protected", "明示選択されましたが、保護対象または有効なSkin枠がないため統合しませんでした。");
                        plan.notes.Add(path+": 保護対象または有効なスキン参照がないため統合しません。");continue;
                    }
                    manual.Add(t);
                }
            }
            if (plan.skinBoneCount == 0 || options.boneMergeMode == BoneMergeMode.Keep) { state.Plan = plan; yield break; }
            var weightedSkinBones = new HashSet<Transform>(usedBy.Keys.Where(t => t));
            plan.weightedSkinBones = weightedSkinBones;

            foreach (var bone in allSkinBones.OrderBy(b => StableHierarchyKey(avatar, b), StringComparer.Ordinal))
            {
                if (token.IsCancellationRequested) throw new OperationCanceledException(token);
                yield return true;
                if (!bone) continue;
                if (protectedBones.Contains(bone)) continue;
                if (BoneMergeConstraintMotion.IsDrivenOrDescendant(bone, plan.constraintDrivenTargets))
                {
                    RejectDecision(plan, bone, "constraint-driven-target",
                        "Constraintで駆動されるTransformまたはその子孫です。駆動姿勢を静的な変位検査で再現できないため保持しました。");
                    continue;
                }
                if (bone == avatar.transform || !bone.parent)
                {
                    RejectDecision(plan, bone, "root-bone", "Avatar rootまたは親のないTransformは統合できません。");
                    continue;
                }
                if (options.boneMergeMode == BoneMergeMode.SelectedToParent && !manual.Contains(bone))
                {
                    RejectDecision(plan, bone, "not-manually-selected", "手動モードで選択されていない骨です。");
                    continue;
                }
                // AAOの"Transformのみ"条件相当。PhysBone/Collider/MA等を実効的に配置する骨は統合しない。
                // (手動SelectedToParentは明示指定のため例外。)
                if (options.boneMergeMode != BoneMergeMode.SelectedToParent && plan.componentHosts.Contains(bone))
                {
                    RejectDecision(plan, bone, "bone-host-component",
                        "Transform以外のComponent(PhysBone/Collider/MA系)が配置されているため統合しません。");
                    continue;
                }

                if (!usedBy.TryGetValue(bone, out var weightedSkins)) weightedSkins = null;
                bool hasSkinInfluence = weightedSkins != null && weightedSkins.Count > 0;
                if (!plan.paletteSkins.TryGetValue(bone, out var paletteSkins) || paletteSkins.Count == 0)
                {
                    RejectDecision(plan, bone, "no-readable-skin", "有効なSkin paletteに含まれていません。");
                    continue;
                }
                var skinSet = hasSkinInfluence ? weightedSkins.ToList() : paletteSkins;

                // 枝分かれ自体はウェイト統合の変形精度に影響しない(bindpose補正が厳密に保つ)。
                // preserveBranchingBonesは削除段階で枝構造を保持する方向に使う。

                Transform target = FindCommonAncestor(bone, skinSet, out int targetHops);
                if(options.boneMergeMode==BoneMergeMode.SelectedToParent){
                    target=bone.parent;targetHops=1;
                    while(target && manual.Contains(target)){target=target.parent;targetHops++;}
                }
                if (!target || targetHops <= 0)
                {
                    RejectDecision(plan, bone, "no-merge-target", "安全な親Transformを見つけられませんでした。");
                    continue;
                }
                // AAOのMergeBoneと同じくbind pose一致は要求しない。統合先スロットは
                // target.worldToLocal * source.localToWorld * sourceBindPose で再バインドするため
                // 現在姿勢で厳密に一致する。安全性はPose検査(1mm)だけで判定する。
                if (!ValidMergeTarget(bone, target))
                {
                    RejectDecision(plan, bone, "degenerate-target-scale", "統合先または自身のScaleが退化しており、再バインド行列を安全に計算できません。");
                    continue;
                }

                if (options.boneMergeMode != BoneMergeMode.SelectedToParent &&
                    targetHops > (options.boneMergeMode == BoneMergeMode.Auto ? 2 : 4))
                {
                    RejectDecision(plan, bone, "target-too-distant", "統合先が遠すぎるため、骨格形状の変化を避けて保持しました。");
                    continue;
                }

                float sum = weightSums.TryGetValue(bone, out var s) ? s : 0f;
                int vertices = Math.Max(1, paletteSkins.Sum(x => x.vertexCount));
                int affected = Math.Max(1, vertexSums.TryGetValue(bone, out var count) ? count : 0);
                float avg = sum / vertices;
                float affectedMean = sum / affected;
                float coverage = Mathf.Clamp01((float)affected / vertices);
                float maxWeight = maxWeights.TryGetValue(bone, out var mw) ? mw : affectedMean;
                bool helper = IsHelperName(bone.name);
                bool outfit = skinSet.All(x => !LooksLikeBodyRenderer(x.skin)) &&
                              (skinSet.Any(x => LooksLikeOutfitRenderer(x.skin)) || LooksLikeOutfitBone(bone));
                if (options.boneMergeMode == BoneMergeMode.Auto)
                {
                    if (options.autoBoneMergeOutfitOnly && !outfit)
                    {
                        RejectDecision(plan, bone, "not-outfit-only", "Autoのoutfit-only設定に合わない骨です。");
                        continue;
                    }
                }

                string worstPose = "rest";
                bool exactEquivalent = hasSkinInfluence && IsBindSpaceEquivalent(plan, bone, target);
                float maxError = hasSkinInfluence
                    ? EvaluateMergeDisplacement(plan, new Dictionary<Transform, Transform> { [bone] = target },
                        new[] { bone }, out worstPose,
                        exactEquivalent ? ExactEquivalentPoseCheckLimit : int.MaxValue,
                        !exactEquivalent,
                        exactEquivalent ? ExactEquivalentVertexSampleLimit : int.MaxValue)
                    : 0f;
                if (float.IsNaN(maxError) || float.IsInfinity(maxError) || maxError > MaximumMergeDeformationMeters)
                {
                    RejectDecision(plan, bone, "deformation-error",
                        $"検査姿勢で最大変位が1 mmを超えたため保持しました（{Mathf.Max(0f, maxError) * 1000f:F3} mm / {worstPose}）。", maxError);
                    continue;
                }

                float risk = BoneRisk(helper, avg, affectedMean, coverage, maxWeight, targetHops,
                    Vector3.Distance(bone.position, target.position));
                plan.candidates.Add(new Candidate
                {
                    bone = bone,
                    target = target,
                    averageWeight = avg,
                    affectedMeanWeight = affectedMean,
                    coverage = coverage,
                    maxWeight = maxWeight,
                    segmentLength = Vector3.Distance(bone.position, bone.parent.position),
                    targetHops = targetHops,
                    depth = Depth(bone),
                    helperName = helper,
                    riskScore = risk,
                    maxDeformationError = maxError,
                    worstPose = worstPose,
                    weighted = hasSkinInfluence,
                    exactEquivalent = exactEquivalent,
                    skins = skinSet.ToList()
                });
                SetDecision(plan, bone, BoneMergePreviewState.Kept, null, "candidate-safe",
                    hasSkinInfluence
                        ? exactEquivalent
                            ? $"静的変換・Bind空間が等価です。代表姿勢でも最大変位 {maxError * 1000f:F3} mm を確認しました。"
                            : $"安全候補です。推定最大変位 {maxError * 1000f:F3} mm。"
                        : "ウェイト影響がない骨です。参照を保護しながらpaletteから除外できます。",
                    maxError);
            }

            int desired = Mathf.Clamp(Mathf.CeilToInt(plan.skinBoneCount * options.boneRemainingRatio), 1, plan.skinBoneCount);
            var orderedCandidates = plan.candidates
                // A weighted child may need this bone as its stable target. Plan those mappings first.
                .OrderBy(c => c.weighted ? 0 : 1)
                .ThenBy(c => c.riskScore)
                .ThenBy(c => c.targetHops)
                .ThenBy(c => c.averageWeight)
                .ThenBy(c => c.segmentLength)
                .ThenByDescending(c => c.depth)
                .ThenBy(c => StableHierarchyKey(avatar, c.bone), StringComparer.Ordinal).ToList();
            foreach (var candidate in orderedCandidates)
            {
                if (token.IsCancellationRequested) throw new OperationCanceledException(token);
                yield return true;
                if (options.boneMergeMode != BoneMergeMode.SelectedToParent && CurrentBoneCount(allSkinBones, plan.selected) <= desired)
                {
                    foreach (var remaining in orderedCandidates.Where(c => c.bone && !plan.selected.ContainsKey(c.bone)))
                    {
                        if (!plan.decisions.TryGetValue(remaining.bone, out var remainingDecision) ||
                            remainingDecision.reasonKey == "candidate-safe")
                            RejectDecision(plan, remaining.bone, "ratio-target-reached", "残存ボーン比率の目標に達したため候補を保持しました。");
                    }
                    break;
                }
                if (!candidate.bone || !candidate.target || plan.selected.ContainsKey(candidate.bone)) continue;

                Transform target = ResolveSelectedTarget(candidate.target, plan.selected);
                if (!target || target == candidate.bone || target.IsChildOf(candidate.bone))
                {
                    RejectDecision(plan, candidate.bone, "merge-cycle", "統合先が選択候補自身の子孫となるため保持しました.");
                    continue;
                }
                // BM4d: 自身・統合先・間の祖先のいずれかがConstraint驱动先なら、再評価で相対変位する。
                if (BoneMergeConstraintMotion.IsDrivenOrDescendant(candidate.bone, plan.constraintDrivenTargets) ||
                    BoneMergeConstraintMotion.IsDrivenOrDescendant(target, plan.constraintDrivenTargets) ||
                    BoneMergeConstraintMotion.CrossesDrivenDestination(candidate.bone, target, plan.constraintDrivenTargets))
                {
                    RejectDecision(plan, candidate.bone, "constraint-driven-target",
                        "自身・統合先・間の祖先のいずれかがConstraintで驱动されるため、統合は変形します。保持しました。");
                    continue;
                }
                if (!ValidMergeTarget(candidate.bone, target))
                {
                    RejectDecision(plan, candidate.bone, "degenerate-target-scale", "最終統合先のScaleが退化しており、再バインド行列を安全に計算できません。");
                    continue;
                }

                // 同じ新target slotを共有する既選択骨もまとめて再評価する。候補が非ウェイト骨でも、
                // 共有slotのbindpose生成元が変わる可能性を見落とさない。
                var trial = new Dictionary<Transform, Transform>(plan.selected) { [candidate.bone] = target };
                // 変形に寄与するのはウェイト付きsourceだけ。非ウェイトsourceまで渡すと
                // BuildLegacyPosesがその親を検査姿勢に加え、既検証の統合にない姿勢で再評価する。
                var weightedSourcesSharingTarget = trial
                    .Where(pair => ResolveSelectedTarget(pair.Value, trial) == target)
                    .Select(pair => pair.Key).Where(source => source &&
                        plan.weightedSkinBones.Contains(source)).Distinct().ToArray();
                // 既選択の共有targetがなく、候補自身のtargetが再解決されておらず、
                // 既選択のウェイト付きsourceと同じSkinを共有しない場合だけ、候補計画時の
                // 姿勢検査結果を再利用できる(同一計算の再実行を避ける)。
                bool sharesSkinWithPriorSelection = plan.selected.Keys.Any(source => source &&
                    plan.paletteSkins.TryGetValue(source, out var owners) &&
                    owners.Any(info => info != null && info.weighted.Contains(source) &&
                                       candidate.skins.Contains(info)));
                bool reusesCandidateVerification = target == candidate.target && !sharesSkinWithPriorSelection &&
                    (weightedSourcesSharingTarget.Length == 0 ||
                     (weightedSourcesSharingTarget.Length == 1 && weightedSourcesSharingTarget[0] == candidate.bone));
                string finalWorstPose = reusesCandidateVerification ? candidate.worstPose ?? "rest" : "rest";
                float finalError = reusesCandidateVerification
                    ? candidate.maxDeformationError
                    : weightedSourcesSharingTarget.Length > 0
                        ? EvaluateMergeDisplacement(plan, trial, weightedSourcesSharingTarget, out finalWorstPose)
                        : 0f;
                if (float.IsNaN(finalError) || float.IsInfinity(finalError) || finalError > MaximumMergeDeformationMeters)
                {
                    RejectDecision(plan, candidate.bone, "selected-target-deformation-error",
                        $"最終統合先まで含めた推定変位が1 mmを超えたため保持しました（{Mathf.Max(0f, finalError) * 1000f:F3} mm / {finalWorstPose}）。", finalError);
                    continue;
                }
                var sourcesUsingCandidateAsTarget = plan.selected.Where(pair => pair.Value == candidate.bone).Select(pair => pair.Key).ToArray();
                if (!CanShareNewTargetSlot(plan, candidate.bone, target, sourcesUsingCandidateAsTarget))
                {
                    RejectDecision(plan, candidate.bone, "shared-target-bind-pose-conflict",
                        "統合先に新スロットを作る際、同じ先を共有する複数骨のbind poseが一致しません。");
                    continue;
                }
                bool canRetargetExisting = true;
                var retargetedErrors = new Dictionary<Transform, float>();
                foreach (var source in sourcesUsingCandidateAsTarget)
                {
                    bool sourceHasSkinInfluence = plan.weightedSkinBones.Contains(source);
                    float sourceError = sourceHasSkinInfluence
                        ? EvaluateMergeDisplacement(plan, trial, new[] { source }, out _)
                        : 0f;
                    if (sourceHasSkinInfluence && (float.IsNaN(sourceError) || float.IsInfinity(sourceError) ||
                        sourceError > MaximumMergeDeformationMeters))
                    {
                        canRetargetExisting = false;
                        break;
                    }
                    retargetedErrors[source] = sourceError;
                }
                if (!canRetargetExisting)
                {
                    RejectDecision(plan, candidate.bone, "required-merge-target", "既に別の骨の統合先として使われており、安全に置き換えられません。");
                    continue;
                }

                foreach (var source in sourcesUsingCandidateAsTarget)
                {
                    plan.selected[source] = target;
                    if (plan.decisions.TryGetValue(source, out var sourceDecision))
                    {
                        sourceDecision.target = target;
                        sourceDecision.maxDeformationError = retargetedErrors[source];
                        sourceDecision.reason = $"推定最大変位 {retargetedErrors[source] * 1000f:F3} mm（上限 1.000 mm）で {target.name} へ再割当します。";
                    }
                }
                plan.selected[candidate.bone] = target;
                bool exactResult = candidate.exactEquivalent && target == candidate.target;
                string selectedReason = candidate.weighted
                    ? exactResult
                        ? $"静的変換・Bind空間が等価なため、代表姿勢の変位 {finalError * 1000f:F3} mm（上限 1.000 mm）で {target.name} へ統合します。"
                        : $"推定最大変位 {finalError * 1000f:F3} mm（上限 1.000 mm）で {target.name} へ統合します。"
                    : $"ウェイト影響がない骨を {target.name} へ統合します。Transform参照は保護されます。";
                SetDecision(plan, candidate.bone, BoneMergePreviewState.Merge, target, "selected",
                    selectedReason, finalError);
            }

            foreach (var candidate in orderedCandidates)
            {
                if (token.IsCancellationRequested) throw new OperationCanceledException(token);
                yield return true;
                if (!candidate.bone || plan.selected.ContainsKey(candidate.bone)) continue;
                if (!plan.decisions.TryGetValue(candidate.bone, out var decision) || decision.reasonKey == "candidate-safe")
                    RejectDecision(plan, candidate.bone, "candidate-not-selected", "安全候補ですが、他の計画条件で選択されませんでした。", candidate.maxDeformationError);
            }

            plan.remainingBoneCount = CurrentBoneCount(allSkinBones, plan.selected);
            plan.allSkinBones = allSkinBones;
            plan.protectedBones = protectedBones;
            if (report != null)
            {
                var candidateByBone = plan.candidates.Where(c => c.bone).ToDictionary(c => c.bone);
                foreach (var note in plan.notes) report.Add(OptimizationSeverity.Warning, "BONE_MERGE_PROTECTED", "", note);
                // BM3計装: 却下・保護理由ごとの件数と例。アバター別の過剰保護原因をベンチで読めるようにする。
                foreach (var group in plan.decisions.GroupBy(pair => pair.Value.reasonKey)
                             .OrderByDescending(group => group.Count())
                             .ThenBy(group => group.Key, StringComparer.Ordinal))
                {
                    var examples = group.Where(pair => pair.Key).Select(pair => Path(avatar, pair.Key))
                        .Take(3);
                    report.Add(OptimizationSeverity.Info, "BONE_MERGE_DECISIONS", "",
                        $"{group.Key}: {group.Count()} bone(s); {group.First().Value.reason} | 例: " +
                        string.Join(" , ", examples));
                }
                foreach (var pair in plan.selected.OrderBy(x => StableHierarchyKey(avatar, x.Key), StringComparer.Ordinal))
                {
                    candidateByBone.TryGetValue(pair.Key, out var c);
                    plan.decisions.TryGetValue(pair.Key, out var decision);
                    report.Add(OptimizationSeverity.Info, "BONE_MERGE_PLANNED", Path(avatar, pair.Key),
                        $"{pair.Key.name} → {pair.Value.name} へウェイト統合。全体影響 {c?.averageWeight ?? 0f:F4} / " +
                        $"頂点カバー {(c?.coverage ?? 0f) * 100f:F1}% / 最大Weight {c?.maxWeight ?? 0f:F2} / " +
                        $"推定最大変位 {(decision?.maxDeformationError ?? c?.maxDeformationError ?? 0f) * 1000f:F3} mm" +
                        (c?.exactEquivalent == true && pair.Value == c.target ? " / 静的Bind等価" : ""));
                }
            }
            bool insufficientTargets = options.boneMergeMode == BoneMergeMode.SelectedToParent
                ? plan.selected.Count < plan.candidates.Count
                : plan.remainingBoneCount > desired;
            if (insufficientTargets)
            {
                string targetText = options.boneMergeMode == BoneMergeMode.SelectedToParent
                    ? "手動選択"
                    : "目標残存 " + desired.ToString(CultureInfo.InvariantCulture);
                plan.limitSummary =
                    $"{targetText} / 計画残存 {plan.remainingBoneCount} / 安全候補 {plan.candidates.Count} / " +
                    $"選択 {plan.selected.Count} / 保護 {plan.protectedBones.Count}。" +
                    $"統合対象が不足した主な理由: {DecisionSummary(plan, 6)}";
                if (report != null)
                    report.Add(OptimizationSeverity.Info, "BONE_MERGE_LIMIT", "", plan.limitSummary);
            }
            state.Plan = plan;
            yield break;
        }



        // Cooperative wrapper used by editor previews. The plan itself is built by the exact
        // synchronous code path above; only the pump decides how many chunks one tick may run.
        internal sealed class PreviewStage : IDisposable
        {
            private readonly GameObject avatar;
            private readonly BonePlanStageState state = new BonePlanStageState();
            private readonly CancellationTokenSource cancellation = new CancellationTokenSource();
            private IEnumerator<bool> iterator;
            private bool disposed;
            private bool done;
            private BoneMergePreview result;

            internal PreviewStage(GameObject avatar, OptimizationConfig options)
            {
                if (!avatar) throw new ArgumentNullException(nameof(avatar));
                if (options == null) throw new ArgumentNullException(nameof(options));
                this.avatar = avatar;
                iterator = BuildPlanStaged(avatar, options, null, cancellation.Token, state).GetEnumerator();
            }

            internal BoneMergePreview Result => result;
            internal bool IsCompleted => done;

            internal bool Advance(double budgetMilliseconds)
            {
                if (disposed) return true;
                if (done) return true;
                long started = System.Diagnostics.Stopwatch.GetTimestamp();
                long budgetTicks = Math.Max(1L, (long)(budgetMilliseconds / 1000.0 *
                    System.Diagnostics.Stopwatch.Frequency));
                while (!done)
                {
                    if (iterator.MoveNext()) { }
                    else
                    {
                        iterator.Dispose();
                        iterator = null;
                        result = ToPreview(state.Plan, avatar);
                        done = true;
                    }
                    if (System.Diagnostics.Stopwatch.GetTimestamp() - started >= budgetTicks) break;
                }
                return done;
            }

            public void Dispose()
            {
                if (disposed) return;
                disposed = true;
                cancellation.Cancel();
                iterator?.Dispose();
                iterator = null;
                cancellation.Dispose();
            }
        }

        private static string DecisionSummary(Plan plan, int take)
        {
            if (plan?.decisions == null || plan.decisions.Count == 0) return "なし";
            return string.Join(" / ", plan.decisions.Where(pair => pair.Key)
                .GroupBy(pair => pair.Value.reasonKey)
                .OrderByDescending(group => group.Count())
                .ThenBy(group => group.Key, StringComparer.Ordinal)
                .Take(take)
                .Select(group => group.Key + "=" + group.Count().ToString(CultureInfo.InvariantCulture)));
        }

        private static BoneMergePreview ToPreview(Plan plan, GameObject avatar)
        {
            var mergeDescriptions = new List<string>();
            foreach (var pair in plan.selected.OrderBy(x => StableHierarchyKey(avatar, x.Key), StringComparer.Ordinal).Take(40))
                mergeDescriptions.Add($"{Path(avatar, pair.Key)} → {pair.Value.name}");
            if (plan.selected.Count > 40) mergeDescriptions.Add($"…ほか {plan.selected.Count - 40}件");
            var entries = new List<BoneMergePreviewEntry>();
            var included = new HashSet<Transform>(plan.allSkinBones);
            foreach (var bone in plan.protectedBones)
            {
                for (var current = bone; current && current != avatar.transform; current = current.parent)
                    included.Add(current);
            }
            foreach (var bone in plan.allSkinBones)
            {
                for (var current = bone; current && current != avatar.transform; current = current.parent)
                    included.Add(current);
            }
            foreach (var bone in included.Where(x => x).OrderBy(Depth)
                         .ThenBy(x => StableHierarchyKey(avatar, x), StringComparer.Ordinal))
            {
                bool willMerge = plan.selected.TryGetValue(bone, out var target);
                bool isProtected = plan.protectedBones.Contains(bone);
                if (!plan.decisions.TryGetValue(bone, out var decision))
                    decision = NewDecision(isProtected ? BoneMergePreviewState.Protected : BoneMergePreviewState.Kept,
                        isProtected ? "protected" : "not-skin-bone",
                        isProtected ? "保護条件に該当します。" : "有効なSkinnedMeshRendererのbone paletteには含まれていません。");
                entries.Add(new BoneMergePreviewEntry(
                    bone,
                    bone.parent && included.Contains(bone.parent) ? bone.parent : null,
                    willMerge ? target : null,
                    willMerge ? BoneMergePreviewState.Merge : isProtected ? BoneMergePreviewState.Protected : decision.state,
                    willMerge ? "merge" : isProtected ? "protected" : "kept",
                    decision.reasonKey,
                    decision.reason,
                    decision.maxDeformationError));
            }
            var previewNotes = new List<string>(plan.notes);
            if (!string.IsNullOrEmpty(plan.limitSummary)) previewNotes.Add(plan.limitSummary);
            return new BoneMergePreview(plan.skinBoneCount, plan.candidates.Count, plan.selected.Count,
                plan.remainingBoneCount, mergeDescriptions, previewNotes.Take(8), entries);
        }

        private static BoneDecision NewDecision(BoneMergePreviewState state, string reasonKey, string reason)
        {
            return new BoneDecision
            {
                state = state,
                reasonKey = reasonKey ?? string.Empty,
                reason = reason ?? string.Empty
            };
        }

        private static void SetDecision(Plan plan, Transform bone, BoneMergePreviewState state, Transform target,
            string reasonKey, string reason, float maxDeformationError = 0f)
        {
            if (plan == null || !bone) return;
            if (plan.decisions.TryGetValue(bone, out var old) && old.state == BoneMergePreviewState.Protected &&
                state != BoneMergePreviewState.Protected) return;
            plan.decisions[bone] = new BoneDecision
            {
                state = state,
                target = target,
                reasonKey = reasonKey ?? string.Empty,
                reason = reason ?? string.Empty,
                maxDeformationError = maxDeformationError
            };
        }

        private static void MarkProtected(Plan plan, Transform bone, string reasonKey, string reason)
        {
            if (!bone) return;
            plan.protectedBones.Add(bone);
            if (!plan.decisions.ContainsKey(bone))
                SetDecision(plan, bone, BoneMergePreviewState.Protected, null, reasonKey, reason);
        }

        private static void RejectDecision(Plan plan, Transform bone, string reasonKey, string reason,
            float maxDeformationError = 0f)
        {
            if (!bone || plan.protectedBones.Contains(bone)) return;
            SetDecision(plan, bone, BoneMergePreviewState.Kept, null, reasonKey, reason, maxDeformationError);
        }

        private static int CurrentBoneCount(HashSet<Transform> allSkinBones,
            Dictionary<Transform, Transform> selected)
        {
            return allSkinBones.Except(selected.Keys).Union(selected.Values.Where(t => t)).Count();
        }

        private static Transform ResolveSelectedTarget(Transform target, Dictionary<Transform, Transform> selected)
        {
            var seen = new HashSet<Transform>();
            while (target && selected.TryGetValue(target, out var next))
            {
                if (!next || !seen.Add(target)) return null;
                target = next;
            }
            return target;
        }

        private static Matrix4x4 Contribution(SkinInfo info, Transform bone) =>
            bone.localToWorldMatrix * info.mesh.bindposes[info.index[bone]];

        // targetがpaletteに無い場合、ApplyToSkinはウェイト付きsourceを優先して新スロットを
        // 1つだけ作る(重複TransformはUniGLTFが畳むため作れない)。同じ新スロットを共有する
        // ウェイト付きsource間でcontributionが一致しないと変位が保証できないため事前に確認する。
        // 既存スロットを再利用する場合は全員同じbindposeを使うのでこの制約は不要。
        private static bool CanShareNewTargetSlot(Plan plan, Transform source, Transform target,
            IEnumerable<Transform> retargetedSources)
        {
            var sources = plan.selected.Where(pair => ResolveSelectedTarget(pair.Value, plan.selected) == target)
                .Select(pair => pair.Key).Concat(retargetedSources ?? Enumerable.Empty<Transform>())
                .Concat(new[] { source })
                .Where(candidate => candidate && plan.weightedSkinBones.Contains(candidate))
                .Distinct().ToArray();
            if (sources.Length < 2) return true;
            // targetが既にpaletteにあるSkinでは新スロットを作らない。新規スロットが必要な
            // Skinだけに絞り、関係するsource同士のcontributionを比較する。
            foreach (var info in plan.skins)
            {
                if (info == null || info.index.ContainsKey(target)) continue;
                Matrix4x4 firstContribution = Matrix4x4.identity;
                bool found = false;
                foreach (var candidate in sources)
                {
                    if (!info.weighted.Contains(candidate) || !info.index.ContainsKey(candidate)) continue;
                    var contribution = Contribution(info, candidate);
                    if (!found)
                    {
                        firstContribution = contribution;
                        found = true;
                        continue;
                    }
                    if (!SameMatrix(firstContribution, contribution)) return false;
                }
            }
            return true;
        }

        // 親子の静的変換とBind空間が等価なら、既存target slotへウェイトを合算しても
        // すべての姿勢で変形が一致する。targetがpaletteに無い場合は新スロット自体が
        // source由来のbindposeを持つため等価。中間に関節アニメーションがある場合は
        // 相対姿勢が固定でないため等価とは扱わない(通常の姿勢検査へ回す)。
        private static bool IsBindSpaceEquivalent(Plan plan, Transform source, Transform target)
        {
            if (plan == null || !source || !target || source == target) return false;
            if (!source.IsChildOf(target)) return false;
            if (plan.motionDriven.Contains(source)) return false;
            for (var current = source; current && current != target; current = current.parent)
                if (current != source && plan.motionDriven.Contains(current)) return false;
            bool checkedAny = false;
            if (!plan.paletteSkins.TryGetValue(source, out var owners)) return false;
            foreach (var info in owners)
            {
                if (info == null || !info.weighted.Contains(source)) continue;
                checkedAny = true;
                if (!info.index.TryGetValue(source, out int sourceIndex)) return false;
                if (!info.index.TryGetValue(target, out int targetIndex)) continue;
                var bindposes = info.mesh.bindposes;
                if (sourceIndex < 0 || targetIndex < 0 ||
                    sourceIndex >= bindposes.Length || targetIndex >= bindposes.Length) return false;
                var derived = target.worldToLocalMatrix * source.localToWorldMatrix * bindposes[sourceIndex];
                if (!SameMatrix(derived, bindposes[targetIndex])) return false;
            }
            return checkedAny;
        }

        // 再バインド行列(target.worldToLocal * source.localToWorld)が安全に計算できるScaleだけを確認する。
        private static bool ValidMergeTarget(Transform source, Transform target)
        {
            if (!source || !target) return false;
            float sourceDeterminant = source.localToWorldMatrix.determinant;
            float targetDeterminant = target.localToWorldMatrix.determinant;
            return !float.IsNaN(sourceDeterminant) && !float.IsInfinity(sourceDeterminant) &&
                   !float.IsNaN(targetDeterminant) && !float.IsInfinity(targetDeterminant) &&
                   Mathf.Abs(sourceDeterminant) >= 1e-10f && Mathf.Abs(targetDeterminant) >= 1e-10f;
        }

        private struct SimpleVertex
        {
            public Vector3 vertex;
            public float weight;
            public Transform source;
            public Matrix4x4 sourceBind;
            public Transform target;
            public Matrix4x4 targetBind;
        }

        private sealed class FullVertex
        {
            public Vector3 vertex;
            public List<(Transform bone, float weight, Matrix4x4 bind)> original;
            public List<(Transform bone, float weight, Matrix4x4 bind)> merged;
        }

        // 統合後の実際のスキン変位を頂点ごとに計測する。Benchと同じ76姿勢ファミリ(+rest)と、
        // 物理/Animation駆動関節の legacy 姿勢を使う。単純なsource寄与だけでなく、ウェイト再正規化・
        // 同一頂点の複数統合の合成・既存スロットのbindpose差をすべて含む(BM4c)。
        // poseLimit: 静的等価候補の代表姿勢確認など、全姿勢が不要な場合の上限。
        // includeLegacyPoses: 相対アニメーションがないと証明済みならlegacy姿勢を省略する。
        // vertexLimit: 静的に等価と証明済みの候補で、実装確認用に評価する頂点数の上限。
        private static float EvaluateMergeDisplacement(Plan plan, Dictionary<Transform, Transform> trial,
            IEnumerable<Transform> changedSources, out string worstPose,
            int poseLimit = int.MaxValue, bool includeLegacyPoses = true, int vertexLimit = int.MaxValue)
        {
            worstPose = "rest";
            if (plan?.avatar == null) return float.PositiveInfinity;
            var sources = changedSources.Where(t => t).Distinct().ToList();
            if (sources.Count == 0) return 0f;
            var context = plan.poseContext ?? (plan.poseContext = BuildPoseContext(plan.avatar));

            var interest = new HashSet<Transform>();
            var relevantSkins = new List<SkinInfo>();
            var seenSkins = new HashSet<SkinInfo>();
            foreach (var source in sources)
            {
                interest.Add(source);
                var resolved = ResolveSelectedTarget(source, trial);
                if (resolved) interest.Add(resolved);
                // sourceが実際にウェイトを持つSkinだけを検査対象にする(全Skin走査を避ける)。
                if (!plan.paletteSkins.TryGetValue(source, out var owners)) continue;
                foreach (var info in owners)
                    if (info != null && info.weighted.Contains(source) && seenSkins.Add(info))
                        relevantSkins.Add(info);
            }
            if (relevantSkins.Count == 0) return 0f;

            var interestingTargets = new HashSet<Transform>();
            // 候補自身だけでなく、trial内の既選択マッピングが作る新slotも評価に必要。
            foreach (var pair in trial)
            {
                var resolved = ResolveSelectedTarget(pair.Value, trial);
                if (resolved) interestingTargets.Add(resolved);
            }

            var simpleVertices = new List<SimpleVertex>();
            var fullVertices = new List<FullVertex>();
            foreach (var info in relevantSkins)
            {
                if (info?.vertices == null || info.weights == null) continue;
                var affected = new HashSet<int>();
                foreach (var source in sources)
                    if (info.influencedVertices.TryGetValue(source, out var list))
                        foreach (var vertexIndex in list) affected.Add(vertexIndex);
                if (affected.Count == 0) continue;

                var bindPoses = info.mesh.bindposes;
                var newSlotBind = BuildNewSlotBindposes(info, trial, interestingTargets);
                var sampledVertices = vertexLimit < affected.Count ? affected.Take(vertexLimit) : (IEnumerable<int>)affected;
                var original = new List<(Transform, float, Matrix4x4)>(4);
                var merged = new Dictionary<Transform, float>(4);
                foreach (int vertexIndex in sampledVertices)
                {
                    var boneWeight = info.weights[vertexIndex];
                    original.Clear();
                    AddInfluence(original, info, bindPoses, boneWeight.boneIndex0, boneWeight.weight0);
                    AddInfluence(original, info, bindPoses, boneWeight.boneIndex1, boneWeight.weight1);
                    AddInfluence(original, info, bindPoses, boneWeight.boneIndex2, boneWeight.weight2);
                    AddInfluence(original, info, bindPoses, boneWeight.boneIndex3, boneWeight.weight3);
                    if (original.Count == 0) continue;
                    float originalSum = 0f;
                    int remappedCount = 0;
                    bool resolveFailed = false;
                    Transform changedSource = null, changedTarget = null;
                    float changedWeight = 0f;
                    Matrix4x4 changedBind = Matrix4x4.identity;
                    foreach (var influence in original)
                    {
                        originalSum += influence.Item2;
                        var resolved = ResolveSelectedTarget(influence.Item1, trial);
                        if (!resolved) { resolveFailed = true; break; }
                        if (resolved == influence.Item1) continue;
                        remappedCount++;
                        changedSource = influence.Item1;
                        changedTarget = resolved;
                        changedWeight = influence.Item2;
                        changedBind = influence.Item3;
                    }
                    if (resolveFailed) return float.PositiveInfinity;

                    // 高速路: この頂点で変わる骨が1本だけ・ウェイト和が1なら、変位は
                    // w * |M_target v - M_source v| に厳密に一致する(他寄与は相殺・切り捨て無し)。
                    if (remappedCount == 1 && Mathf.Abs(originalSum - 1f) <= 1e-6f)
                    {
                        simpleVertices.Add(new SimpleVertex
                        {
                            vertex = info.vertices[vertexIndex],
                            weight = changedWeight,
                            source = changedSource,
                            sourceBind = changedBind,
                            target = changedTarget,
                            targetBind = BindFor(info, bindPoses, newSlotBind, changedTarget)
                        });
                        interest.Add(changedSource);
                        interest.Add(changedTarget);
                        continue;
                    }

                    merged.Clear();
                    foreach (var influence in original)
                    {
                        var resolved = ResolveSelectedTarget(influence.Item1, trial);
                        merged[resolved] = (merged.TryGetValue(resolved, out var acc) ? acc : 0f) + influence.Item2;
                    }
                    Transform bone0 = null, bone1 = null, bone2 = null, bone3 = null;
                    float weight0 = 0f, weight1 = 0f, weight2 = 0f, weight3 = 0f;
                    foreach (var pair in merged)
                    {
                        if (pair.Value <= 0f) continue;
                        if (bone0 == null || pair.Value > weight0)
                        {
                            bone3 = bone2; weight3 = weight2;
                            bone2 = bone1; weight2 = weight1;
                            bone1 = bone0; weight1 = weight0;
                            bone0 = pair.Key; weight0 = pair.Value;
                        }
                        else if (bone1 == null || pair.Value > weight1)
                        {
                            bone3 = bone2; weight3 = weight2;
                            bone2 = bone1; weight2 = weight1;
                            bone1 = pair.Key; weight1 = pair.Value;
                        }
                        else if (bone2 == null || pair.Value > weight2)
                        {
                            bone3 = bone2; weight3 = weight2;
                            bone2 = pair.Key; weight2 = pair.Value;
                        }
                        else if (bone3 == null || pair.Value > weight3)
                        {
                            bone3 = pair.Key; weight3 = pair.Value;
                        }
                    }
                    float sum = weight0 + weight1 + weight2 + weight3;
                    if (sum <= 1e-8f) continue;
                    var full = new FullVertex
                    {
                        vertex = info.vertices[vertexIndex],
                        original = new List<(Transform, float, Matrix4x4)>(original),
                        merged = new List<(Transform, float, Matrix4x4)>(4)
                    };
                    if (bone0 != null) { full.merged.Add((bone0, weight0 / sum, BindFor(info, bindPoses, newSlotBind, bone0))); interest.Add(bone0); }
                    if (bone1 != null) { full.merged.Add((bone1, weight1 / sum, BindFor(info, bindPoses, newSlotBind, bone1))); interest.Add(bone1); }
                    if (bone2 != null) { full.merged.Add((bone2, weight2 / sum, BindFor(info, bindPoses, newSlotBind, bone2))); interest.Add(bone2); }
                    if (bone3 != null) { full.merged.Add((bone3, weight3 / sum, BindFor(info, bindPoses, newSlotBind, bone3))); interest.Add(bone3); }
                    foreach (var influence in original) interest.Add(influence.Item1);
                    fullVertices.Add(full);
                }
            }
            if (simpleVertices.Count == 0 && fullVertices.Count == 0) return 0f;

            var interestAncestors = new HashSet<Transform>();
            foreach (var bone in interest)
                for (var current = bone; current; current = current.parent) interestAncestors.Add(current);

            var poses = new List<DeformationPose>();
            foreach (var pose in context.poses)
            {
                if (pose.joints.Length != 0 && !pose.jointAncestors.Overlaps(interestAncestors)) continue;
                poses.Add(pose);
                if (poses.Count >= poseLimit) break;
            }
            if (includeLegacyPoses && poses.Count < poseLimit)
            {
                foreach (var pose in BuildLegacyPoses(plan, sources, trial))
                {
                    if (pose.joints.Length != 0 && !pose.jointAncestors.Overlaps(interestAncestors)) continue;
                    poses.Add(pose);
                    if (poses.Count >= poseLimit) break;
                }
            }

            float maximum = 0f;
            foreach (var pose in poses)
            {
                foreach (var simple in simpleVertices)
                {
                    var sourceMatrix = PosedWorld(pose, simple.source) * simple.sourceBind;
                    var targetMatrix = PosedWorld(pose, simple.target) * simple.targetBind;
                    float error = Vector3.Distance(sourceMatrix.MultiplyPoint3x4(simple.vertex),
                        targetMatrix.MultiplyPoint3x4(simple.vertex)) * simple.weight;
                    if (float.IsNaN(error) || float.IsInfinity(error)) return float.PositiveInfinity;
                    if (error > maximum) { maximum = error; worstPose = pose.name; }
                    if (maximum > MaximumMergeDeformationMeters) return maximum;
                }
                foreach (var full in fullVertices)
                {
                    var originalPosition = Vector3.zero;
                    foreach (var influence in full.original)
                        originalPosition += (PosedWorld(pose, influence.bone) * influence.bind).MultiplyPoint3x4(full.vertex) * influence.weight;
                    var mergedPosition = Vector3.zero;
                    foreach (var influence in full.merged)
                        mergedPosition += (PosedWorld(pose, influence.bone) * influence.bind).MultiplyPoint3x4(full.vertex) * influence.weight;
                    float error = Vector3.Distance(originalPosition, mergedPosition);
                    if (float.IsNaN(error) || float.IsInfinity(error)) return float.PositiveInfinity;
                    if (error > maximum) { maximum = error; worstPose = pose.name; }
                    if (maximum > MaximumMergeDeformationMeters) return maximum;
                }
            }
            return maximum;
        }

        private static void AddInfluence(List<(Transform, float, Matrix4x4)> list, SkinInfo info,
            Matrix4x4[] bindPoses, int index, float weight)
        {
            if (weight <= 0f || index < 0 || index >= info.bones.Length || index >= bindPoses.Length) return;
            var bone = info.bones[index];
            if (!bone) return;
            list.Add((bone, weight, bindPoses[index]));
        }

        // targetがpaletteに無い場合に作る新スロットのbindposeを計算する。
        // ApplyToSkinと同じくウェイト付きsourceがあればそれを生成元にする。
        private static Dictionary<Transform, Matrix4x4> BuildNewSlotBindposes(SkinInfo info,
            Dictionary<Transform, Transform> trial, ICollection<Transform> onlyTargets = null)
        {
            var result = new Dictionary<Transform, Matrix4x4>();
            var bindPoses = info.mesh.bindposes;
            // ApplyToSkinでも同じ優先規則を使う。パレット順が非ウェイト骨先頭でも、
            // 新slotのbindposeはウェイト付きsourceから確定する。
            var indices = Enumerable.Range(0, Math.Min(info.bones.Length, bindPoses.Length))
                .OrderBy(i => info.weighted.Contains(info.bones[i]) ? 0 : 1)
                .ThenBy(i => i);
            foreach (int i in indices)
            {
                var bone = info.bones[i];
                if (!bone) continue;
                var resolved = ResolveSelectedTarget(bone, trial);
                if (!resolved || resolved == bone || info.index.ContainsKey(resolved) || result.ContainsKey(resolved)) continue;
                if (onlyTargets != null && !onlyTargets.Contains(resolved)) continue;
                result[resolved] = resolved.worldToLocalMatrix * bone.localToWorldMatrix * bindPoses[i];
            }
            return result;
        }

        private static Matrix4x4 BindFor(SkinInfo info, Matrix4x4[] bindPoses,
            Dictionary<Transform, Matrix4x4> newSlotBind, Transform bone)
        {
            if (info.index.TryGetValue(bone, out var index) && index >= 0 && index < bindPoses.Length)
                return bindPoses[index];
            return newSlotBind.TryGetValue(bone, out var bind) ? bind : Matrix4x4.identity;
        }

        private static DeformationPoseContext BuildPoseContext(GameObject avatar)
        {
            var context = new DeformationPoseContext();
            context.poses.Add(new DeformationPose { name = "rest" });
            var animator = avatar.GetComponentsInChildren<Animator>(true).FirstOrDefault();
            if (animator && animator.avatar && animator.avatar.isHuman)
            {
                context.humanoidPosesAvailable = true;
                foreach (var descriptor in BoneMergePoseSet.GenerateStressPoses(new[] { 25, 45 }, 20, 0x51A7))
                {
                    var joints = new List<Transform>();
                    var deltas = new List<Quaternion>();
                    bool resolved = true;
                    foreach (var rotation in descriptor.Rotations)
                    {
                        var joint = animator.GetBoneTransform(rotation.Bone);
                        if (!joint) { resolved = false; break; }
                        joints.Add(joint);
                        deltas.Add(Quaternion.AngleAxis(rotation.Angle, rotation.Axis));
                    }
                    if (!resolved || joints.Count == 0) continue;
                    context.poses.Add(CreatePose(descriptor.Name, joints, deltas));
                }
            }
            return context;
        }

        private static DeformationPose CreatePose(string name, IList<Transform> joints, IList<Quaternion> deltas)
        {
            var pose = new DeformationPose
            {
                name = name,
                joints = joints.ToArray(),
                deltas = deltas.ToArray()
            };
            foreach (var joint in pose.joints)
                for (var current = joint; current; current = current.parent) pose.jointAncestors.Add(current);
            // 祖先関節を先に確定させる(BenchのlocalRotation後掛けを世界行列で再現)。
            foreach (var index in Enumerable.Range(0, joints.Count).OrderBy(i => Depth(joints[i])))
            {
                var joint = joints[index];
                var parentWorld = joint.parent ? PosedWorld(pose, joint.parent) : Matrix4x4.identity;
                var local = Matrix4x4.TRS(joint.localPosition, joint.localRotation * deltas[index], joint.localScale);
                pose.jointWorld[joint] = parentWorld * local;
            }
            return pose;
        }

        // 姿勢適用後のbone.localToWorldMatrix。最も近い回転祖先を探し、restの相対行列で下る。
        private static Matrix4x4 PosedWorld(DeformationPose pose, Transform bone)
        {
            if (!bone) return Matrix4x4.identity;
            if (pose.boneWorld.TryGetValue(bone, out var cached)) return cached;
            var chain = new List<Transform>();
            var current = bone;
            while (current && !pose.jointWorld.ContainsKey(current))
            {
                chain.Add(current);
                current = current.parent;
            }
            var world = current ? pose.jointWorld[current] : Matrix4x4.identity;
            for (int i = chain.Count - 1; i >= 0; i--)
            {
                var node = chain[i];
                var local = node.parent ? node.parent.worldToLocalMatrix * node.localToWorldMatrix : node.localToWorldMatrix;
                world *= local;
                pose.boneWorld[node] = world;
            }
            pose.boneWorld[bone] = world;
            return world;
        }

        // 物理/Constraint/Animation駆動関節の単関節姿勢(Benchは物理を simulation しないため自前で保持)。
        private static List<DeformationPose> BuildLegacyPoses(Plan plan, IEnumerable<Transform> sources,
            Dictionary<Transform, Transform> trial)
        {
            var joints = new List<Transform>();
            var motionDriven = plan.motionDriven ?? (ICollection<Transform>)Array.Empty<Transform>();
            foreach (var source in sources)
            {
                var target = ResolveSelectedTarget(source, trial);
                if (source.parent && !joints.Contains(source.parent)) joints.Add(source.parent);
                var motion = new List<Transform>();
                for (var current = source; current; current = current.parent)
                    if (motionDriven.Contains(current)) motion.Add(current);
                for (var current = target; current; current = current.parent)
                    if (!motion.Contains(current) && motionDriven.Contains(current)) motion.Add(current);
                foreach (var joint in motion)
                {
                    bool movesSource = source == joint || source.IsChildOf(joint);
                    bool movesTarget = target && (target == joint || target.IsChildOf(joint));
                    if (movesSource != movesTarget && !joints.Contains(joint)) joints.Add(joint);
                }
            }
            var poses = new List<DeformationPose>();
            Vector3[] axes = { Vector3.right, Vector3.up, Vector3.forward };
            float[] angles = { -45f, -25f, 25f, 45f };
            foreach (var joint in joints.Take(5))
                foreach (var axis in axes)
                    foreach (float angle in angles)
                        poses.Add(CreatePose("legacy_" + joint.name, new[] { joint },
                            new[] { Quaternion.AngleAxis(angle, axis) }));
            return poses;
        }

        private static void AddWeight(SkinInfo info, Transform[] bones, int vertexIndex, int index, float weight,
            Dictionary<Transform, float> sums, Dictionary<Transform, int> vertices,
            Dictionary<Transform, float> maxWeights,
            Dictionary<Transform, HashSet<SkinInfo>> usedBy,
            Dictionary<Transform, float> bodyMaxWeights)
        {
            if (weight <= 0f || index < 0 || index >= bones.Length || !bones[index]) return;
            var bone = bones[index];
            info.weighted.Add(bone);
            if (!info.influencedVertices.TryGetValue(bone, out var affectedVertices))
                info.influencedVertices[bone] = affectedVertices = new List<int>();
            affectedVertices.Add(vertexIndex);
            sums[bone] = (sums.TryGetValue(bone, out var v) ? v : 0f) + weight;
            vertices[bone] = (vertices.TryGetValue(bone, out var n) ? n : 0) + 1;
            maxWeights[bone] = Mathf.Max(maxWeights.TryGetValue(bone, out var old) ? old : 0f, weight);
            if (info.bodySkin)
                bodyMaxWeights[bone] = Mathf.Max(bodyMaxWeights.TryGetValue(bone, out var bodyOld) ? bodyOld : 0f, weight);
            if (!usedBy.TryGetValue(bone, out var set)) usedBy[bone] = set = new HashSet<SkinInfo>();
            set.Add(info);
        }

        private static Transform FindCommonAncestor(Transform bone, IEnumerable<SkinInfo> skins, out int hops)
        {
            // A parent need not already occur in every skin palette. ApplyToSkin creates the slot.
            hops=bone.parent?1:0;
            return bone.parent;
        }

        private static bool SameMatrix(Matrix4x4 a,Matrix4x4 b)
        {
            for(int k=0;k<16;k++){
                float x=a[k],y=b[k];
                if(float.IsNaN(x)||float.IsInfinity(x)||float.IsNaN(y)||float.IsInfinity(y) ||
                    Mathf.Abs(x-y)>1e-5f*Mathf.Max(1,Mathf.Max(Mathf.Abs(x),Mathf.Abs(y))))return false;
            }
            return true;
        }
        private static bool CanReparentWithoutShear(Transform parent,Transform child)
        {
            var m=parent.worldToLocalMatrix*child.localToWorldMatrix;
            if(!SameMatrix(m,m))return false;
            Vector3 a=m.GetColumn(0),b=m.GetColumn(1),c=m.GetColumn(2);
            if(a.magnitude<1e-7f || b.magnitude<1e-7f || c.magnitude<1e-7f)return false;
            return Mathf.Abs(Vector3.Dot(a.normalized,b.normalized))<1e-4f &&
                Mathf.Abs(Vector3.Dot(a.normalized,c.normalized))<1e-4f && Mathf.Abs(Vector3.Dot(b.normalized,c.normalized))<1e-4f;
        }
        // SMR/Transform以外のComponentが持つ全Transform参照を一度だけ集める(削除判定用)。
        private static HashSet<Transform> CollectExternalReferences(GameObject avatar)
        {
            var set = new HashSet<Transform>();
            foreach (var component in avatar.GetComponentsInChildren<Component>(true).Where(c => c))
            {
                if (component is Transform || component is SkinnedMeshRenderer) continue;
                try
                {
                    var serialized = new SerializedObject(component);
                    var p = serialized.GetIterator();
                    while (p.Next(true))
                    {
                        if (p.propertyType != SerializedPropertyType.ObjectReference) continue;
                        var transform = GetReferencedTransform(p.objectReferenceValue);
                        if (transform) set.Add(transform);
                    }
                }
                catch { }
            }
            return set;
        }

        private static Transform GetReferencedTransform(UnityEngine.Object value)
        {
            if (value is Transform transform) return transform;
            if (value is GameObject gameObject) return gameObject.transform;
            if (value is Component component) return component.transform;
            return null;
        }

        private static void ApplyToSkin(SkinInfo info, Dictionary<Transform, Transform> selected, OptimizationReport report,
            HashSet<Transform> applied)
        {
            if (!info.skin || !info.mesh) return;
            var sourceBones = info.skin.bones ?? Array.Empty<Transform>();
            var sourceBind = info.mesh.bindposes ?? Array.Empty<Matrix4x4>();
            var sourceWeights = info.mesh.boneWeights ?? Array.Empty<BoneWeight>();
            if (sourceBones.Length != sourceBind.Length || sourceWeights.Length != info.mesh.vertexCount) return;
            int originalBoneCount = sourceBones.Length;
            var palette = new List<Transform>(sourceBones);
            var bindList = new List<Matrix4x4>(sourceBind);
            var paletteIndex = new Dictionary<Transform, int>(originalBoneCount);
            for (int i = 0; i < sourceBones.Length; i++)
                if (sourceBones[i]) paletteIndex[sourceBones[i]] = i;
            var remap = Enumerable.Range(0, originalBoneCount).ToArray();
            int changedBones = 0;
            // 同じ新targetを複数sourceが共有するときのslot bindpose元を事前に決める。
            // 非ウェイトsourceがpalette先頭に置かれても、ウェイト付きsourceを必ず優先する。
            var newSlotSources = new Dictionary<Transform, int>();
            for (int i = 0; i < originalBoneCount; i++)
            {
                var source = sourceBones[i];
                if (!source || !selected.TryGetValue(source, out var target) || !target || paletteIndex.ContainsKey(target)) continue;
                if (!newSlotSources.TryGetValue(target, out int previous) ||
                    (!info.weighted.Contains(sourceBones[previous]) && info.weighted.Contains(source)))
                    newSlotSources[target] = i;
            }
            for (int i = 0; i < originalBoneCount; i++)
            {
                var source = sourceBones[i];
                if (!source || !selected.TryGetValue(source, out var target) || !target) continue;
                // 既存スロットがあれば必ずそれを再利用する(重複Transformを作らない)。
                // UniGLTFはpaletteの重複Transformを先頭bindposeへ畳むため、別bindposeの
                // 重複スロットは出力で壊れる。bindpose差による変位は計画側の1mm検査が保証する。
                if (!paletteIndex.TryGetValue(target, out int targetIndex))
                {
                    targetIndex = palette.Count;
                    palette.Add(target);
                    paletteIndex[target] = targetIndex;
                    int bindSourceIndex = newSlotSources.TryGetValue(target, out int origin) ? origin : i;
                    bindList.Add(target.worldToLocalMatrix * sourceBones[bindSourceIndex].localToWorldMatrix *
                                sourceBind[bindSourceIndex]);
                }
                remap[i] = targetIndex;
                changedBones++;
                applied.Add(source);
            }
            if (changedBones == 0) return;

            // ウェイト再構成と未使用paletteの除去を1回のパスで行い、Mesh/SMRへの代入も末尾に集約する。
            var newWeights = new BoneWeight[sourceWeights.Length];
            var usedSlots = new HashSet<int>();
            var merged = new Dictionary<int, float>(4);
            for (int i = 0; i < sourceWeights.Length; i++)
            {
                var w = sourceWeights[i];
                merged.Clear();
                Acc(merged, remap, w.boneIndex0, w.weight0);
                Acc(merged, remap, w.boneIndex1, w.weight1);
                Acc(merged, remap, w.boneIndex2, w.weight2);
                Acc(merged, remap, w.boneIndex3, w.weight3);
                int index0 = -1, index1 = -1, index2 = -1, index3 = -1;
                float weight0 = 0f, weight1 = 0f, weight2 = 0f, weight3 = 0f;
                foreach (var pair in merged)
                {
                    if (pair.Value <= 0f) continue;
                    if (index0 < 0 || pair.Value > weight0)
                    {
                        index3 = index2; weight3 = weight2;
                        index2 = index1; weight2 = weight1;
                        index1 = index0; weight1 = weight0;
                        index0 = pair.Key; weight0 = pair.Value;
                    }
                    else if (index1 < 0 || pair.Value > weight1)
                    {
                        index3 = index2; weight3 = weight2;
                        index2 = index1; weight2 = weight1;
                        index1 = pair.Key; weight1 = pair.Value;
                    }
                    else if (index2 < 0 || pair.Value > weight2)
                    {
                        index3 = index2; weight3 = weight2;
                        index2 = pair.Key; weight2 = pair.Value;
                    }
                    else if (index3 < 0 || pair.Value > weight3)
                    {
                        index3 = pair.Key; weight3 = pair.Value;
                    }
                }
                float sum = weight0 + weight1 + weight2 + weight3;
                if (sum <= 1e-8f)
                {
                    newWeights[i] = new BoneWeight();
                    continue;
                }
                var nw = new BoneWeight
                {
                    boneIndex0 = index0,
                    weight0 = weight0 / sum,
                    boneIndex1 = index1 >= 0 ? index1 : 0,
                    weight1 = weight1 / sum,
                    boneIndex2 = index2 >= 0 ? index2 : 0,
                    weight2 = weight2 / sum,
                    boneIndex3 = index3 >= 0 ? index3 : 0,
                    weight3 = weight3 / sum
                };
                if (index0 >= 0) usedSlots.Add(index0);
                if (index1 >= 0) usedSlots.Add(index1);
                if (index2 >= 0) usedSlots.Add(index2);
                if (index3 >= 0) usedSlots.Add(index3);
                newWeights[i] = nw;
            }

            var finalBones = palette.ToArray();
            var finalBinds = bindList.ToArray();
            if (usedSlots.Count > 0 && usedSlots.Count < palette.Count)
            {
                var oldToNew = new int[palette.Count];
                for (int i = 0; i < oldToNew.Length; i++) oldToNew[i] = -1;
                var compactBones = new Transform[usedSlots.Count];
                var compactBinds = new Matrix4x4[usedSlots.Count];
                int next = 0;
                foreach (int oldIndex in usedSlots.OrderBy(i => i))
                {
                    oldToNew[oldIndex] = next;
                    compactBones[next] = palette[oldIndex];
                    compactBinds[next] = bindList[oldIndex];
                    next++;
                }
                for (int i = 0; i < newWeights.Length; i++)
                {
                    var w = newWeights[i];
                    if (w.weight0 > 0f && w.boneIndex0 >= 0 && w.boneIndex0 < oldToNew.Length)
                        w.boneIndex0 = oldToNew[w.boneIndex0];
                    if (w.weight1 > 0f && w.boneIndex1 >= 0 && w.boneIndex1 < oldToNew.Length)
                        w.boneIndex1 = oldToNew[w.boneIndex1];
                    if (w.weight2 > 0f && w.boneIndex2 >= 0 && w.boneIndex2 < oldToNew.Length)
                        w.boneIndex2 = oldToNew[w.boneIndex2];
                    if (w.weight3 > 0f && w.boneIndex3 >= 0 && w.boneIndex3 < oldToNew.Length)
                        w.boneIndex3 = oldToNew[w.boneIndex3];
                    newWeights[i] = w;
                }
                finalBones = compactBones;
                finalBinds = compactBinds;
            }

            info.mesh.bindposes = finalBinds;
            info.skin.bones = finalBones;
            info.mesh.boneWeights = newWeights;
            EditorUtility.SetDirty(info.mesh);
            EditorUtility.SetDirty(info.skin);
            report.Add(OptimizationSeverity.Info, "BONE_MERGE_SKIN", info.skin.name,
                $"このRendererで {changedBones} ボーンのウェイトを親側へ統合しました。スキンパレットは {originalBoneCount} → {finalBones.Length}。");
        }

        private static void Acc(Dictionary<int, float> values, int[] remap, int index, float weight)
        {
            if (weight <= 0f || index < 0 || index >= remap.Length) return;
            int key = remap[index];
            values[key] = (values.TryGetValue(key, out var v) ? v : 0f) + weight;
        }

        private static float BoneRisk(bool helper, float averageWeight, float affectedMean, float coverage,
            float maxWeight, int targetHops, float targetDistance)
        {
            // Avatar Transmute独自の統合リスク。絶対距離はアバターScale差を受けるため弱く効かせる。
            float score = helper ? -0.30f : 0f;
            score += Mathf.Clamp01(averageWeight * 4f) * 0.30f;
            score += Mathf.Clamp01(affectedMean) * 0.18f;
            score += Mathf.Clamp01(coverage) * 0.22f;
            score += Mathf.Clamp01(maxWeight) * 0.24f;
            score += Mathf.Clamp01((targetHops - 1) / 3f) * 0.20f;
            score += Mathf.Clamp01(targetDistance / 0.20f) * 0.06f;
            return score;
        }

        private static bool HasMultipleWeightedBranches(Transform bone, HashSet<Transform> weightedBones)
        {
            if (!bone || bone.childCount <= 1) return false;
            int branches = 0;
            for (int i = 0; i < bone.childCount; i++)
            {
                var child = bone.GetChild(i);
                bool used = weightedBones.Any(b => b && (b == child || b.IsChildOf(child)));
                if (used && ++branches > 1) return true;
            }
            return false;
        }

        internal static bool LooksLikeOutfitBone(Transform bone)
        {
            if (!bone) return false;
            string n = bone.name ?? string.Empty;
            string[] terms = {
                "hair", "skirt", "dress", "coat", "jacket", "sleeve", "cloth", "outfit", "ribbon", "bow", "cape", "hood",
                "tail", "ear", "accessory", "garter", "stocking", "sock", "shoe", "boot", "glove",
                "髪", "スカート", "衣装", "袖", "リボン", "尻尾", "しっぽ", "耳", "アクセ"
            };
            return OptimizationNameTokens.ContainsAny(n, terms);
        }

        internal static bool LooksLikeBodyRenderer(SkinnedMeshRenderer skin)
        {
            if (!skin) return false;
            string n = skin.name ?? string.Empty;
            string[] terms = { "body", "face", "head", "skin", "basebody", "base_body", "eye", "teeth", "tongue", "顔", "素体", "身体", "ボディ" };
            return OptimizationNameTokens.ContainsAny(n, terms);
        }

        internal static bool LooksLikeOutfitRenderer(SkinnedMeshRenderer skin)
        {
            if (!skin || LooksLikeBodyRenderer(skin)) return false;
            string n = skin.name ?? string.Empty;
            string[] terms = {
                "hair", "coat", "jacket", "skirt", "dress", "cloth", "clothes", "outfit", "sleeve", "shirt", "blouse",
                "pants", "shorts", "stocking", "sock", "shoe", "boot", "glove", "ribbon", "bow", "cape", "hood", "mantle",
                "tail", "ear", "accessory", "garter", "underwear", "necklace", "髪", "服", "衣装", "スカート", "袖", "靴", "尻尾", "しっぽ", "耳", "リボン"
            };
            return OptimizationNameTokens.ContainsAny(n, terms);
        }

        private static bool IsHelperName(string name)
        {
            return OptimizationNameTokens.ContainsAny(name,
                "twist", "roll", "helper", "adjust", "extra", "dummy", "aux", "support");
        }

        private static int Depth(Transform t)
        {
            int d = 0;
            for (; t && t.parent; t = t.parent) d++;
            return d;
        }

        internal static string StableHierarchyKey(GameObject avatar, Transform t)
        {
            if (!avatar || !t) return string.Empty;
            var parts = new List<string>();
            for (var current = t; current && current != avatar.transform; current = current.parent)
                parts.Add((current.name ?? string.Empty) + "[" +
                          current.GetSiblingIndex().ToString("D8", CultureInfo.InvariantCulture) + "]");
            parts.Reverse();
            return string.Join("/", parts);
        }

        private static string Path(GameObject avatar, Transform t)
        {
            try { return HierarchyId.Label(avatar.transform, t); }
            catch { return t ? t.name : ""; }
        }
    }
}
