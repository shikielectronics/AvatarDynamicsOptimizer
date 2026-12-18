using System;
using UnityEngine;

namespace SHIKI.AvatarOptimization
{
    /// <summary>
    /// Builds vertex-level locks for facial expression and eye/mouth regions.
    /// These locks constrain edge collapses without excluding an entire renderer.
    /// </summary>
    internal static class ReductionRegionProtection
    {
        internal const float ExpressionDeltaThreshold = 0.0001f;
        private const float ExpressionDeltaThresholdSquared = ExpressionDeltaThreshold * ExpressionDeltaThreshold;

        internal static bool[] BuildVertexLocks(GameObject avatar, Renderer renderer, Mesh mesh)
        {
            if (!mesh || !mesh.isReadable || mesh.vertexCount == 0) return null;

            bool hasFaceShapes = HasFaceExpressionShapes(mesh);
            bool hasNamedInterior = IsDedicatedInteriorName(renderer ? renderer.name : null) ||
                                    IsDedicatedInteriorName(mesh.name);
            var materials = renderer ? renderer.sharedMaterials : null;
            bool hasInteriorMaterial = false;
            if (materials != null)
                for (int i = 0; i < materials.Length; i++)
                    if (materials[i] && IsEyeOrMouthInterior(materials[i].name))
                    { hasInteriorMaterial = true; break; }

            if (!hasFaceShapes && !hasNamedInterior && !hasInteriorMaterial) return null;

            var locked = new bool[mesh.vertexCount];
            bool any = false;
            if (hasFaceShapes && renderer is SkinnedMeshRenderer skin)
                any |= LockHeadDominantVertices(avatar, skin, mesh, locked);

            if (hasFaceShapes)
                any |= LockExpressionVertices(mesh, locked);

            if (hasNamedInterior)
            {
                for (int vertex = 0; vertex < locked.Length; vertex++) locked[vertex] = true;
                any = true;
            }

            if (hasInteriorMaterial && materials != null)
            {
                int subMeshCount = Math.Min(mesh.subMeshCount, materials.Length);
                for (int subMesh = 0; subMesh < subMeshCount; subMesh++)
                {
                    if (!materials[subMesh] || !IsEyeOrMouthInterior(materials[subMesh].name)) continue;
                    var indices = mesh.GetIndices(subMesh);
                    for (int i = 0; i < indices.Length; i++)
                    {
                        int vertex = indices[i];
                        if ((uint)vertex >= (uint)locked.Length) continue;
                        locked[vertex] = true;
                        any = true;
                    }
                }
            }

            return any ? locked : null;
        }

        /// <summary>
        /// Builds soft per-vertex QEM importance weights (&gt;= 1) for facial / expression / eye /
        /// mouth regions instead of binary locks. Used for deep targets (such as Android 15k/20k)
        /// so body/outfit/hair simplify first and the face is only gently simplified if required.
        /// </summary>
        internal static float[] BuildVertexImportance(GameObject avatar, Renderer renderer, Mesh mesh)
        {
            if (!mesh || !mesh.isReadable || mesh.vertexCount == 0) return null;

            bool hasFaceShapes = HasFaceExpressionShapes(mesh);
            bool hasNamedInterior = IsDedicatedInteriorName(renderer ? renderer.name : null) ||
                                    IsDedicatedInteriorName(mesh.name);
            var materials = renderer ? renderer.sharedMaterials : null;
            bool hasInteriorMaterial = false;
            if (materials != null)
                for (int i = 0; i < materials.Length; i++)
                    if (materials[i] && IsEyeOrMouthInterior(materials[i].name))
                    { hasInteriorMaterial = true; break; }

            if (!hasFaceShapes && !hasNamedInterior && !hasInteriorMaterial) return null;

            var weights = new float[mesh.vertexCount];
            for (int i = 0; i < weights.Length; i++) weights[i] = 1f;
            bool any = false;

            if (hasFaceShapes && renderer is SkinnedMeshRenderer skin)
            {
                var headMask = new bool[mesh.vertexCount];
                if (LockHeadDominantVertices(avatar, skin, mesh, headMask))
                {
                    for (int i = 0; i < headMask.Length; i++)
                        if (headMask[i]) { weights[i] = Math.Max(weights[i], 6f); any = true; }
                }
            }

            if (hasFaceShapes)
            {
                var exprMask = new bool[mesh.vertexCount];
                if (LockExpressionVertices(mesh, exprMask))
                {
                    for (int i = 0; i < exprMask.Length; i++)
                        if (exprMask[i]) { weights[i] = Math.Max(weights[i], 12f); any = true; }
                }
            }

            if (hasNamedInterior)
            {
                for (int i = 0; i < weights.Length; i++) weights[i] = Math.Max(weights[i], 25f);
                any = true;
            }

            if (hasInteriorMaterial && materials != null)
            {
                int subMeshCount = Math.Min(mesh.subMeshCount, materials.Length);
                for (int subMesh = 0; subMesh < subMeshCount; subMesh++)
                {
                    if (!materials[subMesh] || !IsEyeOrMouthInterior(materials[subMesh].name)) continue;
                    var indices = mesh.GetIndices(subMesh);
                    for (int i = 0; i < indices.Length; i++)
                    {
                        int vertex = indices[i];
                        if ((uint)vertex >= (uint)weights.Length) continue;
                        weights[vertex] = Math.Max(weights[vertex], 25f);
                        any = true;
                    }
                }
            }

            return any ? weights : null;
        }

        internal static bool HasFaceExpressionShapes(Mesh mesh)
        {
            if (!mesh) return false;
            for (int shape = 0; shape < mesh.blendShapeCount; shape++)
                if (IsFaceExpressionShape(mesh.GetBlendShapeName(shape))) return true;
            return false;
        }

        internal static bool IsFaceExpressionShape(string name)
        {
            if (string.IsNullOrEmpty(name)) return false;
            if (OptimizationNameTokens.ContainsAny(name,
                "blink", "wink", "viseme", "vrc", "eye", "eyes", "eyelid", "mouth", "mth", "lip",
                "smile", "laugh", "frown", "pout", "squint", "happy", "sad", "angry", "joy", "sorrow",
                "relaxed", "surprised", "neutral", "fun", "cry", "tears", "blush", "cheek", "tired", "sleep",
                "shy", "fear", "panic", "worry", "confuse", "embarrass", "expression", "aa", "ih", "ou", "ee", "oh"))
                return true;

            return name.IndexOf("まばたき", StringComparison.OrdinalIgnoreCase) >= 0 ||
                   name.IndexOf("表情", StringComparison.OrdinalIgnoreCase) >= 0 ||
                   name.IndexOf("口", StringComparison.OrdinalIgnoreCase) >= 0 ||
                   name.IndexOf("目", StringComparison.OrdinalIgnoreCase) >= 0 ||
                   name.IndexOf("笑", StringComparison.OrdinalIgnoreCase) >= 0 ||
                   name.IndexOf("怒", StringComparison.OrdinalIgnoreCase) >= 0 ||
                   name.IndexOf("悲", StringComparison.OrdinalIgnoreCase) >= 0 ||
                   name.IndexOf("喜", StringComparison.OrdinalIgnoreCase) >= 0 ||
                   name.IndexOf("驚", StringComparison.OrdinalIgnoreCase) >= 0 ||
                   name.IndexOf("困", StringComparison.OrdinalIgnoreCase) >= 0 ||
                   name.IndexOf("泣", StringComparison.OrdinalIgnoreCase) >= 0 ||
                   name.IndexOf("頬", StringComparison.OrdinalIgnoreCase) >= 0 ||
                   name.IndexOf("照", StringComparison.OrdinalIgnoreCase) >= 0 ||
                   name.IndexOf("眠", StringComparison.OrdinalIgnoreCase) >= 0;
        }

        internal static long MinimumTriangleCount(Mesh mesh, bool[] lockedVertices)
        {
            if (!mesh) return 0;
            long triangleCount = CoreMeshUtility.CountTriangles(mesh);
            if (triangleCount <= 0) return 0;
            if (lockedVertices == null || lockedVertices.Length != mesh.vertexCount) return 1;

            long fullyLocked = 0;
            for (int subMesh = 0; subMesh < mesh.subMeshCount; subMesh++)
            {
                if (mesh.GetTopology(subMesh) != MeshTopology.Triangles) continue;
                var indices = mesh.GetIndices(subMesh);
                for (int i = 0; i + 2 < indices.Length; i += 3)
                {
                    int a = indices[i], b = indices[i + 1], c = indices[i + 2];
                    if ((uint)a < (uint)lockedVertices.Length && (uint)b < (uint)lockedVertices.Length &&
                        (uint)c < (uint)lockedVertices.Length && lockedVertices[a] && lockedVertices[b] && lockedVertices[c])
                        fullyLocked++;
                }
            }
            return Math.Max(1, Math.Min(triangleCount, fullyLocked));
        }

        private static bool LockHeadDominantVertices(GameObject avatar, SkinnedMeshRenderer skin, Mesh mesh, bool[] locked)
        {
            var boneWeights = mesh.boneWeights;
            var bones = skin.bones;
            if (boneWeights == null || boneWeights.Length != mesh.vertexCount || bones == null || bones.Length == 0)
                return false;

            Transform head = null;
            var animator = avatar ? avatar.GetComponent<Animator>() : null;
            if (animator && animator.isHuman) head = animator.GetBoneTransform(HumanBodyBones.Head);
            if (!head)
                for (int i = 0; i < bones.Length; i++)
                    if (bones[i] && OptimizationNameTokens.ContainsAny(bones[i].name, "head", "頭"))
                    { head = bones[i]; break; }
            if (!head) return false;

            bool any = false;
            for (int vertex = 0; vertex < boneWeights.Length; vertex++)
            {
                BoneWeight weight = boneWeights[vertex];
                float headWeight = 0f;
                float otherDominant = 0f;
                Accumulate(weight.boneIndex0, weight.weight0, bones, head, ref headWeight, ref otherDominant);
                Accumulate(weight.boneIndex1, weight.weight1, bones, head, ref headWeight, ref otherDominant);
                Accumulate(weight.boneIndex2, weight.weight2, bones, head, ref headWeight, ref otherDominant);
                Accumulate(weight.boneIndex3, weight.weight3, bones, head, ref headWeight, ref otherDominant);
                if (headWeight > 0f && headWeight >= otherDominant)
                {
                    locked[vertex] = true;
                    any = true;
                }
            }
            return any;
        }

        private static void Accumulate(int boneIndex, float weight, Transform[] bones, Transform head,
            ref float headWeight, ref float otherDominant)
        {
            if (weight <= 0f || (uint)boneIndex >= (uint)bones.Length || !bones[boneIndex]) return;
            Transform bone = bones[boneIndex];
            if (bone == head || bone.IsChildOf(head)) headWeight += weight;
            else otherDominant = Math.Max(otherDominant, weight);
        }

        private static bool LockExpressionVertices(Mesh mesh, bool[] locked)
        {
            var deltas = new Vector3[mesh.vertexCount];
            bool any = false;
            for (int shape = 0; shape < mesh.blendShapeCount; shape++)
            {
                if (!IsFaceExpressionShape(mesh.GetBlendShapeName(shape))) continue;
                int frameCount = mesh.GetBlendShapeFrameCount(shape);
                for (int frame = 0; frame < frameCount; frame++)
                {
                    mesh.GetBlendShapeFrameVertices(shape, frame, deltas, null, null);
                    for (int vertex = 0; vertex < deltas.Length; vertex++)
                    {
                        if (deltas[vertex].sqrMagnitude <= ExpressionDeltaThresholdSquared) continue;
                        locked[vertex] = true;
                        any = true;
                    }
                }
            }
            return any;
        }

        private static bool IsDedicatedInteriorName(string name)
        {
            if (!IsEyeOrMouthInterior(name)) return false;
            return !OptimizationNameTokens.ContainsAny(name, "head", "face", "hair", "body", "skin");
        }

        private static bool IsEyeOrMouthInterior(string name)
        {
            if (string.IsNullOrEmpty(name)) return false;
            if (OptimizationNameTokens.ContainsAny(name,
                "eye", "eyes", "eyeball", "iris", "pupil", "sclera", "cornea", "mouth", "oral", "teeth",
                "tooth", "tongue", "gum", "fang", "lip", "inner mouth"))
                return true;
            return name.IndexOf("眼球", StringComparison.OrdinalIgnoreCase) >= 0 ||
                   name.IndexOf("歯", StringComparison.OrdinalIgnoreCase) >= 0 ||
                   name.IndexOf("舌", StringComparison.OrdinalIgnoreCase) >= 0 ||
                   name.IndexOf("口内", StringComparison.OrdinalIgnoreCase) >= 0;
        }
    }
}
