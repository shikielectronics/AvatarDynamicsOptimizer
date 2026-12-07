using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using UnityEngine;

namespace SHIKI.AvatarOptimization
{
    /// <summary>
    /// ボーン統合の変形検査で使う姿勢ファミリ(BM4d)。製品コードが検証ハーネスへ依存しないよう、
    /// 姿勢定義をEditor/Optimization側に置く。RegressionOptimizationBenchはこの定義を参照する。
    /// 旧RegressionOptimizationBenchMetrics.GenerateStressPosesと同じ生成規則・命名・seed動作。
    /// </summary>
    internal static class BoneMergePoseSet
    {
        internal sealed class JointRotation
        {
            internal HumanBodyBones Bone;
            internal float Angle;
            internal Vector3 Axis;

            internal JointRotation(HumanBodyBones bone, float angle, Vector3 axis)
            {
                Bone = bone;
                Angle = angle;
                Axis = axis.sqrMagnitude > 0f ? axis.normalized : Vector3.right;
            }
        }

        internal sealed class PoseDescriptor
        {
            internal string Name;
            internal JointRotation[] Rotations;

            internal PoseDescriptor(string name, IEnumerable<JointRotation> rotations)
            {
                Name = name ?? "pose";
                Rotations = (rotations ?? Enumerable.Empty<JointRotation>()).ToArray();
            }
        }

        internal static PoseDescriptor[] GenerateStressPoses(int[] angles, int randomPoseCount, int seed)
        {
            if (angles == null || angles.Length == 0) throw new ArgumentException("At least one angle is required.", nameof(angles));
            if (randomPoseCount < 0) throw new ArgumentOutOfRangeException(nameof(randomPoseCount));
            HumanBodyBones[] limbs =
            {
                HumanBodyBones.LeftShoulder, HumanBodyBones.LeftUpperArm, HumanBodyBones.LeftLowerArm, HumanBodyBones.LeftHand,
                HumanBodyBones.RightShoulder, HumanBodyBones.RightUpperArm, HumanBodyBones.RightLowerArm, HumanBodyBones.RightHand,
                HumanBodyBones.LeftUpperLeg, HumanBodyBones.LeftLowerLeg, HumanBodyBones.LeftFoot,
                HumanBodyBones.RightUpperLeg, HumanBodyBones.RightLowerLeg, HumanBodyBones.RightFoot
            };
            var poses = new List<PoseDescriptor>();
            foreach (int angle in angles)
                foreach (var bone in limbs)
                    foreach (int sign in new[] { -1, 1 })
                        poses.Add(new PoseDescriptor(BoneName(bone) + (sign < 0 ? "_m" : "_p") + Math.Abs(angle),
                            new[] { new JointRotation(bone, angle * sign, Vector3.right) }));

            var random = new DeterministicRandom(unchecked((uint)seed));
            Vector3[] axes = { Vector3.right, Vector3.up, Vector3.forward };
            for (int pose = 0; pose < randomPoseCount; pose++)
            {
                var rotations = new List<JointRotation>(limbs.Length);
                foreach (var bone in limbs)
                {
                    float angle = (float)(random.NextDouble() * 90d - 45d);
                    var axis = axes[random.Next(axes.Length)];
                    rotations.Add(new JointRotation(bone, angle, axis));
                }
                poses.Add(new PoseDescriptor("random_" + (pose + 1).ToString("D2", CultureInfo.InvariantCulture), rotations));
            }
            return poses.ToArray();
        }

        private static string BoneName(HumanBodyBones bone) => bone.ToString();

        private sealed class DeterministicRandom
        {
            private uint state;
            internal DeterministicRandom(uint seed) { state = seed == 0 ? 0x9E3779B9u : seed; }
            private uint NextUInt()
            {
                uint value = state;
                value ^= value << 13; value ^= value >> 17; value ^= value << 5;
                state = value;
                return value;
            }
            internal double NextDouble() => (NextUInt() & 0x00FFFFFFu) / 16777216d;
            internal int Next(int maximum) => maximum <= 1 ? 0 : (int)(NextUInt() % (uint)maximum);
        }
    }
}