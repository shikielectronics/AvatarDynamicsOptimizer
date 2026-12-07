using System;
using UnityEngine;

namespace SHIKI.AvatarOptimization
{
    /// <summary>Interpolates legacy four-influence skin weights without per-collapse allocations.</summary>
    internal static class ReductionBoneWeightUtility
    {
        internal static bool HasMoreThanFourInfluences(Mesh mesh)
        {
            if (!mesh) return false;
            var influences = mesh.GetBonesPerVertex();
            for (int i = 0; i < influences.Length; i++)
                if (influences[i] > 4) return true;
            return false;
        }

        /// <summary>
        /// Returns why the skin would corrupt the reduction, or null when it is safe. A palette is
        /// rejected only when a vertex carries a non-zero weight on a null or out-of-range bone slot;
        /// unused null slots left behind by Modular Avatar bakes are ignored so the renderer stays
        /// reducible.
        /// </summary>
        internal static string InvalidWeightedBoneReason(Mesh mesh, SkinnedMeshRenderer renderer)
        {
            if (!renderer) return null;
            if (!mesh) return "The source mesh is missing.";

            Transform[] bones = renderer.bones;
            Matrix4x4[] bindposes = mesh.bindposes;
            if (bones == null)
                return "The skin bone palette is missing.";
            if (bones.Length != bindposes.Length)
                return "The skin bone palette does not match the bind pose palette.";

            BoneWeight[] weights = mesh.boneWeights;
            if (weights == null || weights.Length == 0) return null;
            if (weights.Length != mesh.vertexCount)
                return "The skin weights do not match the source vertex count.";

            for (int vertex = 0; vertex < weights.Length; vertex++)
            {
                BoneWeight weight = weights[vertex];
                string reason = ValidateWeightedBone(weight.boneIndex0, weight.weight0, bones, vertex) ??
                                ValidateWeightedBone(weight.boneIndex1, weight.weight1, bones, vertex) ??
                                ValidateWeightedBone(weight.boneIndex2, weight.weight2, bones, vertex) ??
                                ValidateWeightedBone(weight.boneIndex3, weight.weight3, bones, vertex);
                if (reason != null) return reason;
            }
            return null;
        }

        private static string ValidateWeightedBone(int boneIndex, float weight, Transform[] bones, int vertex)
        {
            if (weight <= 0f) return null;
            if ((uint)boneIndex >= (uint)bones.Length)
                return $"Vertex {vertex} has a non-zero weight for missing bone palette slot {boneIndex}.";
            if (!bones[boneIndex])
                return $"Vertex {vertex} has a non-zero weight for null bone palette slot {boneIndex}.";
            return null;
        }

        internal static BoneWeight Interpolate(BoneWeight a, BoneWeight b, float factor,
            int[] boneIndices, float[] boneWeights)
        {
            if (boneIndices == null || boneIndices.Length < 8 || boneWeights == null || boneWeights.Length < 8)
                throw new ArgumentException("Bone weight merge buffers must contain at least eight entries.");

            Array.Clear(boneIndices, 0, 8);
            Array.Clear(boneWeights, 0, 8);
            float t = Mathf.Clamp01(factor);
            int count = 0;
            Add(a.boneIndex0, a.weight0 * (1f - t), boneIndices, boneWeights, ref count);
            Add(a.boneIndex1, a.weight1 * (1f - t), boneIndices, boneWeights, ref count);
            Add(a.boneIndex2, a.weight2 * (1f - t), boneIndices, boneWeights, ref count);
            Add(a.boneIndex3, a.weight3 * (1f - t), boneIndices, boneWeights, ref count);
            Add(b.boneIndex0, b.weight0 * t, boneIndices, boneWeights, ref count);
            Add(b.boneIndex1, b.weight1 * t, boneIndices, boneWeights, ref count);
            Add(b.boneIndex2, b.weight2 * t, boneIndices, boneWeights, ref count);
            Add(b.boneIndex3, b.weight3 * t, boneIndices, boneWeights, ref count);

            BoneWeight result = default;
            float total = 0f;
            for (int slot = 0; slot < 4; slot++)
            {
                int best = -1;
                float bestWeight = 0f;
                for (int i = 0; i < count; i++)
                    if (boneWeights[i] > bestWeight ||
                        (boneWeights[i] == bestWeight && boneWeights[i] > 0f &&
                         (best < 0 || boneIndices[i] < boneIndices[best])))
                    {
                        best = i;
                        bestWeight = boneWeights[i];
                    }

                if (best < 0 || bestWeight <= 0f) break;
                Set(ref result, slot, boneIndices[best], bestWeight);
                total += bestWeight;
                boneWeights[best] = -1f;
            }

            if (total <= 1e-12f || float.IsNaN(total) || float.IsInfinity(total)) return default;
            result.weight0 /= total;
            result.weight1 /= total;
            result.weight2 /= total;
            result.weight3 /= total;
            return result;
        }

        private static void Add(int boneIndex, float weight, int[] indices, float[] weights, ref int count)
        {
            if (boneIndex < 0 || weight <= 0f || float.IsNaN(weight) || float.IsInfinity(weight)) return;
            for (int i = 0; i < count; i++)
            {
                if (indices[i] != boneIndex) continue;
                weights[i] += weight;
                return;
            }
            if (count >= 8) return;
            indices[count] = boneIndex;
            weights[count] = weight;
            count++;
        }

        private static void Set(ref BoneWeight weight, int slot, int boneIndex, float amount)
        {
            switch (slot)
            {
                case 0: weight.boneIndex0 = boneIndex; weight.weight0 = amount; break;
                case 1: weight.boneIndex1 = boneIndex; weight.weight1 = amount; break;
                case 2: weight.boneIndex2 = boneIndex; weight.weight2 = amount; break;
                case 3: weight.boneIndex3 = boneIndex; weight.weight3 = amount; break;
            }
        }
    }
}
