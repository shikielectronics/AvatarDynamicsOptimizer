using System;
using System.Collections.Generic;
using UnityEngine;

namespace SHIKI.AvatarOptimization
{
    internal sealed class OcclusionPoseRotation
    {
        internal readonly HumanBodyBones Bone;
        internal readonly Vector3 Axis;
        internal readonly float Angle;

        internal OcclusionPoseRotation(HumanBodyBones bone, Vector3 axis, float angle)
        {
            Bone = bone;
            Axis = axis;
            Angle = angle;
        }
    }

    // 検証状態の定義。骨解決やUnityオブジェクトを作らずに済むので、単体テストで形を検証できる。
    internal sealed class OcclusionPoseDefinition
    {
        internal readonly string Name;
        internal readonly OcclusionPoseRotation[] Rotations;
        internal readonly bool OverrideBlendShapes;
        internal readonly float BlendShapeWeight;

        internal OcclusionPoseDefinition(string name, OcclusionPoseRotation[] rotations,
            bool overrideBlendShapes = false, float blendShapeWeight = 0f)
        {
            Name = name;
            Rotations = rotations ?? Array.Empty<OcclusionPoseRotation>();
            OverrideBlendShapes = overrideBlendShapes;
            BlendShapeWeight = blendShapeWeight;
        }

        internal bool HasRotation(HumanBodyBones bone, Vector3 axis, float angle)
        {
            for (int index = 0; index < Rotations.Length; index++)
            {
                var rotation = Rotations[index];
                if (rotation.Bone != bone || Math.Abs(rotation.Angle - angle) > 0.01f) continue;
                if (Vector3.Dot(rotation.Axis.normalized, axis.normalized) > 0.999f) return true;
            }
            return false;
        }

        internal int RotationCount => Rotations.Length;
    }

    // 隠れ面削除の検証が使う状態の一覧。Optimizerの検証パスと検証ハーネスが同じ定義を読む。
    // 立位・着座・屈伸・深い屈伸・足首・首と頭の旋回/傾き・肩上げ・腕の前上げ・腕の横上げ・
    // 形状の両極端を必ず含む。
    internal static class OcclusionPoseDefinitions
    {
        internal static readonly OcclusionPoseDefinition[] Standard =
        {
            new OcclusionPoseDefinition("rest", Array.Empty<OcclusionPoseRotation>()),
            new OcclusionPoseDefinition("sitting_hips_knees_90", new[]
            {
                new OcclusionPoseRotation(HumanBodyBones.Hips, Vector3.right, 90f),
                new OcclusionPoseRotation(HumanBodyBones.LeftUpperLeg, Vector3.right, 90f),
                new OcclusionPoseRotation(HumanBodyBones.RightUpperLeg, Vector3.right, 90f),
                new OcclusionPoseRotation(HumanBodyBones.LeftLowerLeg, Vector3.right, 90f),
                new OcclusionPoseRotation(HumanBodyBones.RightLowerLeg, Vector3.right, 90f),
                new OcclusionPoseRotation(HumanBodyBones.LeftFoot, Vector3.right, -10f),
                new OcclusionPoseRotation(HumanBodyBones.RightFoot, Vector3.right, -10f)
            }),
            new OcclusionPoseDefinition("crouch", new[]
            {
                new OcclusionPoseRotation(HumanBodyBones.Hips, Vector3.right, 25f),
                new OcclusionPoseRotation(HumanBodyBones.LeftUpperLeg, Vector3.right, 35f),
                new OcclusionPoseRotation(HumanBodyBones.RightUpperLeg, Vector3.right, 35f),
                new OcclusionPoseRotation(HumanBodyBones.LeftLowerLeg, Vector3.right, 90f),
                new OcclusionPoseRotation(HumanBodyBones.RightLowerLeg, Vector3.right, 90f),
                new OcclusionPoseRotation(HumanBodyBones.LeftFoot, Vector3.right, -10f),
                new OcclusionPoseRotation(HumanBodyBones.RightFoot, Vector3.right, -10f)
            }),
            new OcclusionPoseDefinition("deep_squat", new[]
            {
                new OcclusionPoseRotation(HumanBodyBones.Hips, Vector3.right, 30f),
                new OcclusionPoseRotation(HumanBodyBones.LeftUpperLeg, Vector3.right, 70f),
                new OcclusionPoseRotation(HumanBodyBones.RightUpperLeg, Vector3.right, 70f),
                new OcclusionPoseRotation(HumanBodyBones.LeftLowerLeg, Vector3.right, 115f),
                new OcclusionPoseRotation(HumanBodyBones.RightLowerLeg, Vector3.right, 115f),
                new OcclusionPoseRotation(HumanBodyBones.LeftFoot, Vector3.right, -18f),
                new OcclusionPoseRotation(HumanBodyBones.RightFoot, Vector3.right, -18f)
            }),
            // 左右を逆へ曲げ、底屈と背屈を1回のベイクで両方見る。
            new OcclusionPoseDefinition("ankle_flex", new[]
            {
                new OcclusionPoseRotation(HumanBodyBones.LeftFoot, Vector3.right, 32f),
                new OcclusionPoseRotation(HumanBodyBones.RightFoot, Vector3.right, -30f),
                new OcclusionPoseRotation(HumanBodyBones.LeftToes, Vector3.right, -20f),
                new OcclusionPoseRotation(HumanBodyBones.RightToes, Vector3.right, 20f)
            }),
            // 首の旋回と頭の傾きを同時に倒す。襟・髪・帽子のズレを1回で拾う。
            new OcclusionPoseDefinition("neck_rotation", new[]
            {
                new OcclusionPoseRotation(HumanBodyBones.Neck, Vector3.up, 30f),
                new OcclusionPoseRotation(HumanBodyBones.Neck, Vector3.right, 25f),
                new OcclusionPoseRotation(HumanBodyBones.Head, Vector3.up, 20f),
                new OcclusionPoseRotation(HumanBodyBones.Head, Vector3.forward, 22f)
            }),
            new OcclusionPoseDefinition("shoulder_rotation", new[]
            {
                new OcclusionPoseRotation(HumanBodyBones.LeftShoulder, Vector3.forward, 25f),
                new OcclusionPoseRotation(HumanBodyBones.RightShoulder, Vector3.forward, -25f)
            }),
            new OcclusionPoseDefinition("arm_forward", new[]
            {
                new OcclusionPoseRotation(HumanBodyBones.LeftUpperArm, Vector3.forward, 85f),
                new OcclusionPoseRotation(HumanBodyBones.RightUpperArm, Vector3.forward, -85f),
                new OcclusionPoseRotation(HumanBodyBones.LeftLowerArm, Vector3.forward, 25f),
                new OcclusionPoseRotation(HumanBodyBones.RightLowerArm, Vector3.forward, -25f)
            }),
            new OcclusionPoseDefinition("arm_out", new[]
            {
                new OcclusionPoseRotation(HumanBodyBones.LeftUpperArm, Vector3.right, 85f),
                new OcclusionPoseRotation(HumanBodyBones.RightUpperArm, Vector3.right, -85f),
                new OcclusionPoseRotation(HumanBodyBones.LeftLowerArm, Vector3.forward, 20f),
                new OcclusionPoseRotation(HumanBodyBones.RightLowerArm, Vector3.forward, -20f)
            }),
            // 衣装・体型Shapeの両極端。襟や袖が最も開く状態と体型を変えた状態を検証する。
            new OcclusionPoseDefinition("cover_blendshapes_0", Array.Empty<OcclusionPoseRotation>(), true, 0f),
            new OcclusionPoseDefinition("cover_blendshapes_100", Array.Empty<OcclusionPoseRotation>(), true, 100f)
        };

        internal static OcclusionPoseDefinition Find(string name) =>
            Array.Find(Standard, definition => definition.Name == name);
    }

    // 削除候補の検証パスと検証ハーネスが使う唯一の姿勢適用。呼び出し側が角度を作らないこと。
    internal sealed class OcclusionPoseState
    {
        internal readonly string Name;
        internal readonly Dictionary<Transform, Quaternion> Rotations;
        internal readonly bool OverrideBlendShapes;
        internal readonly float BlendShapeWeight;

        internal OcclusionPoseState(string name, bool overrideBlendShapes = false, float blendShapeWeight = 0f)
        {
            Name = name;
            Rotations = new Dictionary<Transform, Quaternion>();
            OverrideBlendShapes = overrideBlendShapes;
            BlendShapeWeight = blendShapeWeight;
        }
    }

    internal sealed class OcclusionPoseSet
    {
        internal readonly List<OcclusionPoseState> States;
        internal readonly Dictionary<Transform, Quaternion> OriginalRotations;
        private readonly List<SkinnedMeshRenderer> shapeRenderers = new List<SkinnedMeshRenderer>();
        private readonly List<float[]> shapeWeights = new List<float[]>();

        private OcclusionPoseSet(List<OcclusionPoseState> states, Dictionary<Transform, Quaternion> originals)
        {
            States = states;
            OriginalRotations = originals;
        }

        internal static OcclusionPoseSet Create(GameObject root, Animator animator)
        {
            var states = new List<OcclusionPoseState>();
            var originals = new Dictionary<Transform, Quaternion>();
            var set = new OcclusionPoseSet(states, originals);
            if (!animator || !animator.avatar || !animator.avatar.isValid || !animator.avatar.isHuman) return set;

            foreach (var definition in OcclusionPoseDefinitions.Standard)
            {
                if (definition.OverrideBlendShapes) continue;
                var state = new OcclusionPoseState(definition.Name);
                foreach (var rotation in definition.Rotations)
                    Add(state, animator, originals, rotation.Bone, rotation.Axis, rotation.Angle);
                // restは骨が無くても常に検証する。其它は解決できた骨が無いなら検証できない。
                if (state.Rotations.Count == 0 && definition.Name != "rest") continue;
                states.Add(state);
            }

            if (root) set.CaptureBlendShapes(root);
            if (set.shapeRenderers.Count > 0)
            {
                foreach (var definition in OcclusionPoseDefinitions.Standard)
                    if (definition.OverrideBlendShapes)
                        states.Add(new OcclusionPoseState(definition.Name, true, definition.BlendShapeWeight));
            }
            return set;
        }

        internal void Apply(OcclusionPoseState state)
        {
            Restore();
            if (state == null) return;
            foreach (var rotation in state.Rotations)
                if (rotation.Key && OriginalRotations.TryGetValue(rotation.Key, out var original))
                    rotation.Key.localRotation = original * rotation.Value;
            if (!state.OverrideBlendShapes) return;
            for (int index = 0; index < shapeRenderers.Count; index++)
            {
                var skin = shapeRenderers[index];
                if (!skin || !skin.sharedMesh) continue;
                var weights = shapeWeights[index];
                for (int shape = 0; shape < weights.Length && shape < skin.sharedMesh.blendShapeCount; shape++)
                    skin.SetBlendShapeWeight(shape, state.BlendShapeWeight);
            }
        }

        internal void Restore()
        {
            foreach (var rotation in OriginalRotations)
                if (rotation.Key) rotation.Key.localRotation = rotation.Value;
            for (int index = 0; index < shapeRenderers.Count; index++)
            {
                var skin = shapeRenderers[index];
                if (!skin || !skin.sharedMesh) continue;
                var weights = shapeWeights[index];
                for (int shape = 0; shape < weights.Length && shape < skin.sharedMesh.blendShapeCount; shape++)
                    skin.SetBlendShapeWeight(shape, weights[shape]);
            }
        }

        private void CaptureBlendShapes(GameObject root)
        {
            foreach (var skin in root.GetComponentsInChildren<SkinnedMeshRenderer>(true))
            {
                if (!skin || !skin.sharedMesh || skin.sharedMesh.blendShapeCount == 0) continue;
                var weights = new float[skin.sharedMesh.blendShapeCount];
                for (int shape = 0; shape < weights.Length; shape++) weights[shape] = skin.GetBlendShapeWeight(shape);
                shapeRenderers.Add(skin);
                shapeWeights.Add(weights);
            }
        }

        private static void Add(OcclusionPoseState state, Animator animator,
            Dictionary<Transform, Quaternion> originals, HumanBodyBones bone, Vector3 axis, float angle)
        {
            if (axis.sqrMagnitude < 0.5f) return;
            var transform = animator.GetBoneTransform(bone);
            if (!transform) return;
            if (!originals.ContainsKey(transform)) originals.Add(transform, transform.localRotation);
            var rotation = Quaternion.AngleAxis(angle, axis.normalized);
            // 同一骨への複数回転は合成して1状態にまとめる（首の旋回と頭の傾きなど）。
            state.Rotations[transform] = state.Rotations.TryGetValue(transform, out var existing)
                ? existing * rotation
                : rotation;
        }
    }
}
