using System;
using System.Collections.Generic;
using System.Linq;
using SHIKI.AvatarOptimization.Safety;
using Unity.Collections;
using UnityEngine;

namespace SHIKI.AvatarOptimization.Algorithms
{
    public sealed class StaticToSkinnedResult
    {
        public int ConvertedRenderers;
        public int SkippedRenderers;
    }

    /// <summary>
    /// Converts active static MeshRenderers (e.g. hats, hairpins, glasses, accessories attached
    /// to armature bones) into SkinnedMeshRenderers bound 100% to their nearest ancestor bone.
    /// Strictly Copy-on-Write: source meshes are never mutated. Once converted, SkinnedMeshMerger
    /// can consolidate them into existing SkinnedMeshRenderers, reducing Basic Meshes and draw calls.
    /// </summary>
    public static class StaticToSkinnedMeshConverter
    {
        public static StaticToSkinnedResult ConvertAll(GameObject root, OptimizationConfig config,
            AvatarReferenceGraph graph, OptimizationReport report, AssetCloneRegistry clones)
        {
            var result = new StaticToSkinnedResult();
            if (!root) return result;
            config ??= new OptimizationConfig();
            clones ??= new AssetCloneRegistry();

            var meshRenderers = root.GetComponentsInChildren<MeshRenderer>(true)
                .Where(r => r && r.enabled && r.gameObject.activeInHierarchy)
                .ToArray();
            if (meshRenderers.Length == 0) return result;

            var knownBones = CollectKnownBones(root);

            for (int i = 0; i < meshRenderers.Length; i++)
            {
                var mr = meshRenderers[i];
                if (!mr) continue;
                var mf = mr.GetComponent<MeshFilter>();
                if (!mf || !mf.sharedMesh || !mf.sharedMesh.isReadable)
                {
                    result.SkippedRenderers++;
                    continue;
                }

                if (config.conservativeReferenceProtection && graph != null &&
                    (graph.IsProtected(mr, ProtectionScope.MeshGeometry) ||
                     graph.IsProtected(mr, ProtectionScope.RendererEnabled) ||
                     graph.IsProtected(mr.gameObject, ProtectionScope.GameObjectActive)))
                {
                    result.SkippedRenderers++;
                    continue;
                }

                var sourceMesh = mf.sharedMesh;
                if (sourceMesh.vertexCount <= 0)
                {
                    result.SkippedRenderers++;
                    continue;
                }

                Transform targetBone = FindNearestBoneAncestor(mr.transform, root.transform, knownBones);
                if (!targetBone) targetBone = root.transform;

                var go = mr.gameObject;
                var materials = mr.sharedMaterials;
                var shadowCasting = mr.shadowCastingMode;
                var receiveShadows = mr.receiveShadows;
                var lightProbeUsage = mr.lightProbeUsage;
                var reflectionProbeUsage = mr.reflectionProbeUsage;
                var probeAnchor = mr.probeAnchor;
                var motionVectors = mr.motionVectorGenerationMode;
                var allowOcclusion = mr.allowOcclusionWhenDynamic;
                var sortingLayerId = mr.sortingLayerID;
                var sortingOrder = mr.sortingOrder;
                var renderingLayerMask = mr.renderingLayerMask;

                var clonedMesh = UnityEngine.Object.Instantiate(sourceMesh);
                clonedMesh.name = sourceMesh.name + "_Skinned";

                int vc = clonedMesh.vertexCount;
                var countArr = new byte[vc];
                var weightArr = new BoneWeight1[vc];
                for (int v = 0; v < vc; v++)
                {
                    countArr[v] = 1;
                    weightArr[v] = new BoneWeight1 { boneIndex = 0, weight = 1f };
                }
                using (var counts = new NativeArray<byte>(countArr, Allocator.Temp))
                using (var weights = new NativeArray<BoneWeight1>(weightArr, Allocator.Temp))
                    clonedMesh.SetBoneWeights(counts, weights);

                Matrix4x4 bindpose = targetBone.worldToLocalMatrix * mr.transform.localToWorldMatrix;
                clonedMesh.bindposes = new[] { bindpose };
                clones.RegisterClone(sourceMesh, clonedMesh);

                UnityEngine.Object.DestroyImmediate(mr);
                UnityEngine.Object.DestroyImmediate(mf);

                var smr = go.AddComponent<SkinnedMeshRenderer>();
                smr.sharedMesh = clonedMesh;
                smr.sharedMaterials = materials;
                smr.bones = new[] { targetBone };
                smr.rootBone = targetBone;
                smr.localBounds = clonedMesh.bounds;
                smr.shadowCastingMode = shadowCasting;
                smr.receiveShadows = receiveShadows;
                smr.lightProbeUsage = lightProbeUsage;
                smr.reflectionProbeUsage = reflectionProbeUsage;
                smr.probeAnchor = probeAnchor;
                smr.motionVectorGenerationMode = motionVectors;
                smr.allowOcclusionWhenDynamic = allowOcclusion;
                smr.sortingLayerID = sortingLayerId;
                smr.sortingOrder = sortingOrder;
                smr.renderingLayerMask = renderingLayerMask;

                result.ConvertedRenderers++;
                report?.Add(OptimizationSeverity.Info, "STATIC_MESH_SKINNED", go.name,
                    $"Converted static MeshRenderer to SkinnedMeshRenderer bound to bone '{targetBone.name}'.");
            }

            return result;
        }

        private static HashSet<Transform> CollectKnownBones(GameObject root)
        {
            var bones = new HashSet<Transform>();
            foreach (var smr in root.GetComponentsInChildren<SkinnedMeshRenderer>(true))
            {
                if (!smr) continue;
                if (smr.rootBone) bones.Add(smr.rootBone);
                if (smr.bones != null)
                {
                    for (int i = 0; i < smr.bones.Length; i++)
                        if (smr.bones[i]) bones.Add(smr.bones[i]);
                }
            }
            foreach (var animator in root.GetComponentsInChildren<Animator>(true))
            {
                if (!animator || !animator.isHuman) continue;
                for (int i = 0; i < (int)HumanBodyBones.LastBone; i++)
                {
                    try
                    {
                        var b = animator.GetBoneTransform((HumanBodyBones)i);
                        if (b) bones.Add(b);
                    }
                    catch { }
                }
            }
            return bones;
        }

        private static Transform FindNearestBoneAncestor(Transform current, Transform root, HashSet<Transform> knownBones)
        {
            Transform cur = current ? current.parent : null;
            while (cur && cur != root)
            {
                if (knownBones.Contains(cur)) return cur;
                cur = cur.parent;
            }
            return current && current.parent ? current.parent : root;
        }
    }
}
