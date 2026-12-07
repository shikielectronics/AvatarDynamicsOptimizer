using System;
using System.Collections.Generic;
using System.Linq;
using SHIKI.AvatarOptimization.Pipeline;
using SHIKI.AvatarOptimization.Safety;
using SHIKI.AvatarOptimization.Safety.Animation;
using UnityEngine;
using UnityEngine.Rendering;

namespace SHIKI.AvatarOptimization.Algorithms
{
    public sealed class SkinnedMeshMergeResult
    {
        public int MergedGroups;
        public int MergedStaticGroups;
        public int RemovedRenderers;
        public int ReducedMaterialSlots;
        public int ReducedBlendShapesMerged;
    }

    public static class SkinnedMeshMerger
    {
        private const float WeightTolerance = 1e-3f;
        private const float BindPoseTolerance = 1e-5f;
        private const int UvChannelCount = 8;

        private enum RendererKind
        {
            Skinned = 0,
            Static = 1
        }

        private struct RendererCompatKey : IEquatable<RendererCompatKey>
        {
            public RendererKind Kind;
            public bool Transparent;
            public int Layer;
            public bool HasBones;
            public int SkinningQuality;
            public int ProbeAnchorId;
            public int ProbeVolumeId;
            public int SortingLayerId;
            public int SortingOrder;
            public ShadowCastingMode ShadowCastingMode;
            public bool ReceiveShadows;
            public LightProbeUsage LightProbeUsage;
            public ReflectionProbeUsage ReflectionProbeUsage;
            public MotionVectorGenerationMode MotionVectorGenerationMode;
            public uint RenderingLayerMask;
            public bool AllowOcclusionWhenDynamic;
            public int LightmapIndex;
            public int RealtimeLightmapIndex;
            public Vector4 LightmapScaleOffset;
            public Vector4 RealtimeLightmapScaleOffset;
            public bool UpdateWhenOffscreen;

            public bool Equals(RendererCompatKey other)
            {
                return Kind == other.Kind &&
                       Transparent == other.Transparent &&
                       Layer == other.Layer &&
                       HasBones == other.HasBones &&
                       SkinningQuality == other.SkinningQuality &&
                       ProbeAnchorId == other.ProbeAnchorId &&
                       ProbeVolumeId == other.ProbeVolumeId &&
                       SortingLayerId == other.SortingLayerId &&
                       SortingOrder == other.SortingOrder &&
                       ShadowCastingMode == other.ShadowCastingMode &&
                       ReceiveShadows == other.ReceiveShadows &&
                       LightProbeUsage == other.LightProbeUsage &&
                       ReflectionProbeUsage == other.ReflectionProbeUsage &&
                       MotionVectorGenerationMode == other.MotionVectorGenerationMode &&
                       RenderingLayerMask == other.RenderingLayerMask &&
                       AllowOcclusionWhenDynamic == other.AllowOcclusionWhenDynamic &&
                       LightmapIndex == other.LightmapIndex &&
                       RealtimeLightmapIndex == other.RealtimeLightmapIndex &&
                       LightmapScaleOffset == other.LightmapScaleOffset &&
                       RealtimeLightmapScaleOffset == other.RealtimeLightmapScaleOffset &&
                       UpdateWhenOffscreen == other.UpdateWhenOffscreen;
            }

            public override bool Equals(object obj) => obj is RendererCompatKey other && Equals(other);

            public override int GetHashCode()
            {
                unchecked
                {
                    int hash = (int)Kind;
                    hash = (hash * 397) ^ (Transparent ? 1 : 0);
                    hash = (hash * 397) ^ Layer;
                    hash = (hash * 397) ^ (HasBones ? 1 : 0);
                    hash = (hash * 397) ^ SkinningQuality;
                    hash = (hash * 397) ^ ProbeAnchorId;
                    hash = (hash * 397) ^ ProbeVolumeId;
                    hash = (hash * 397) ^ SortingLayerId;
                    hash = (hash * 397) ^ SortingOrder;
                    hash = (hash * 397) ^ (int)ShadowCastingMode;
                    hash = (hash * 397) ^ (ReceiveShadows ? 1 : 0);
                    hash = (hash * 397) ^ (int)LightProbeUsage;
                    hash = (hash * 397) ^ (int)ReflectionProbeUsage;
                    hash = (hash * 397) ^ (int)MotionVectorGenerationMode;
                    hash = (hash * 397) ^ (int)RenderingLayerMask;
                    hash = (hash * 397) ^ (AllowOcclusionWhenDynamic ? 1 : 0);
                    hash = (hash * 397) ^ LightmapIndex;
                    hash = (hash * 397) ^ RealtimeLightmapIndex;
                    hash = (hash * 397) ^ LightmapScaleOffset.GetHashCode();
                    hash = (hash * 397) ^ RealtimeLightmapScaleOffset.GetHashCode();
                    hash = (hash * 397) ^ (UpdateWhenOffscreen ? 1 : 0);
                    return hash;
                }
            }

            public static RendererCompatKey For(Renderer renderer, bool transparent, bool hasBones)
            {
                var skin = renderer as SkinnedMeshRenderer;
                return new RendererCompatKey
                {
                    Kind = skin ? RendererKind.Skinned : RendererKind.Static,
                    Transparent = transparent,
                    Layer = renderer.gameObject.layer,
                    HasBones = hasBones,
                    SkinningQuality = skin ? (int)skin.quality : 0,
                    ProbeAnchorId = renderer.probeAnchor ? renderer.probeAnchor.GetInstanceID() : 0,
                    ProbeVolumeId = renderer.lightProbeProxyVolumeOverride
                        ? renderer.lightProbeProxyVolumeOverride.GetInstanceID()
                        : 0,
                    SortingLayerId = renderer.sortingLayerID,
                    SortingOrder = renderer.sortingOrder,
                    ShadowCastingMode = renderer.shadowCastingMode,
                    ReceiveShadows = renderer.receiveShadows,
                    LightProbeUsage = renderer.lightProbeUsage,
                    ReflectionProbeUsage = renderer.reflectionProbeUsage,
                    MotionVectorGenerationMode = renderer.motionVectorGenerationMode,
                    RenderingLayerMask = renderer.renderingLayerMask,
                    AllowOcclusionWhenDynamic = renderer.allowOcclusionWhenDynamic,
                    LightmapIndex = renderer.lightmapIndex,
                    RealtimeLightmapIndex = renderer.realtimeLightmapIndex,
                    LightmapScaleOffset = renderer.lightmapScaleOffset,
                    RealtimeLightmapScaleOffset = renderer.realtimeLightmapScaleOffset,
                    UpdateWhenOffscreen = skin && skin.updateWhenOffscreen
                };
            }
        }

        private sealed class MeshBuffer
        {
            public Mesh Mesh;
            public Vector3[] Vertices;
            public Vector3[] Normals;
            public Vector4[] Tangents;
            public Color32[] Colors;
            public Vector2[][] Uvs;
            public int[][] Triangles;
            public bool OnlyTriangles;
            public BoneWeight[] BoneWeights;
            public Matrix4x4[] Bindposes;
            public bool SkinningLoaded;

            public void EnsureSkinning()
            {
                if (SkinningLoaded) return;
                BoneWeights = Mesh.boneWeights;
                Bindposes = Mesh.bindposes;
                SkinningLoaded = true;
            }
        }

        private sealed class SourceEntry
        {
            public Renderer Renderer;
            public SkinnedMeshRenderer Skinned;
            public MeshRenderer MeshRenderer;
            public MeshFilter Filter;
            public Mesh Mesh;
            public MeshBuffer Buffer;
            public string Path;
            public Matrix4x4 ToHost;
            public Matrix4x4 ToHostInverse;
            public string[] FinalShapeNames;
        }

        private sealed class MergedShapeEntry
        {
            public StructureShape Shape;
            public int VertexOffset;
            public Renderer OriginRenderer;
        }

        public static SkinnedMeshMergeResult Merge(GameObject workingRoot, AvatarReferenceGraph graph,
            OptimizationConfig config, OptimizationReport report, AssetCloneRegistry registry, BindingRemapPlan plan)
        {
            var result = new SkinnedMeshMergeResult();
            if (!workingRoot || config == null || !config.mergeSkinnedMeshes) return result;

            if (config.conservativeReferenceProtection && graph != null && graph.UnresolvedEntries.Count > 0)
            {
                report?.Add(OptimizationSeverity.Info, "SMR_MERGE_UNKNOWN_REFERENCES", workingRoot.name,
                    "Unresolved animation references exist; mesh merging was skipped conservatively.");
                return result;
            }

            var buckets = new Dictionary<RendererCompatKey, List<Renderer>>();
            var bucketOrder = new List<RendererCompatKey>();
            foreach (var renderer in workingRoot.GetComponentsInChildren<Renderer>(true))
            {
                if (renderer is SkinnedMeshRenderer skin)
                {
                    if (!IsSafeSkinnedCandidate(skin, graph)) continue;
                    AddCandidate(buckets, bucketOrder,
                        RendererCompatKey.For(skin, IsTransparent(skin), HasBones(skin)), skin);
                }
                else if (renderer is MeshRenderer meshRenderer)
                {
                    if (!IsSafeStaticCandidate(meshRenderer, graph)) continue;
                    AddCandidate(buckets, bucketOrder,
                        RendererCompatKey.For(meshRenderer, IsTransparent(meshRenderer), false), meshRenderer);
                }
            }

            var buffers = new Dictionary<Mesh, MeshBuffer>();
            foreach (var key in bucketOrder)
            {
                var group = buckets[key];
                if (group.Count < 2) continue;
                if (!TryMergeGroup(workingRoot, group, config, report, registry, plan, graph, buffers, result))
                    continue;
                result.MergedGroups++;
                if (group[0] is MeshRenderer) result.MergedStaticGroups++;
            }

            if (plan != null && plan.HasChanges)
                AnimationBindingRemapper.RemapWorkingAvatar(workingRoot, plan, registry);

            return result;
        }

        private static void AddCandidate(Dictionary<RendererCompatKey, List<Renderer>> buckets,
            List<RendererCompatKey> order, RendererCompatKey key, Renderer renderer)
        {
            if (buckets.TryGetValue(key, out var existing))
            {
                existing.Add(renderer);
                return;
            }

            buckets[key] = new List<Renderer> { renderer };
            order.Add(key);
        }

        private static bool HasBones(SkinnedMeshRenderer skin) =>
            skin.bones != null && skin.bones.Length > 0;

        private static bool IsSafeSkinnedCandidate(SkinnedMeshRenderer skin, AvatarReferenceGraph graph)
        {
            if (!skin || !IsSafeCommonCandidate(skin, graph)) return false;
            var mesh = skin.sharedMesh;
            if (!mesh || !mesh.isReadable || mesh.vertexCount == 0 || mesh.subMeshCount == 0) return false;
            if (!HasOnlyTriangleSubmeshes(mesh)) return false;
            if (skin.sharedMaterials.Length < mesh.subMeshCount) return false;
            return true;
        }

        private static bool IsSafeStaticCandidate(MeshRenderer renderer, AvatarReferenceGraph graph)
        {
            if (!renderer || !IsSafeCommonCandidate(renderer, graph)) return false;
            var filter = renderer.GetComponent<MeshFilter>();
            if (!filter) return false;
            var mesh = filter.sharedMesh;
            if (!mesh || !mesh.isReadable || mesh.vertexCount == 0 || mesh.subMeshCount == 0) return false;
            if (!HasOnlyTriangleSubmeshes(mesh)) return false;
            if (mesh.blendShapeCount > 0) return false;
            if (renderer.sharedMaterials.Length < mesh.subMeshCount) return false;
            if (renderer.additionalVertexStreams) return false;
            return true;
        }

        private static bool HasOnlyTriangleSubmeshes(Mesh mesh)
        {
            for (int submesh = 0; submesh < mesh.subMeshCount; submesh++)
                if (mesh.GetTopology(submesh) != MeshTopology.Triangles) return false;
            return mesh.subMeshCount > 0;
        }

        private static bool IsSafeCommonCandidate(Renderer renderer, AvatarReferenceGraph graph)
        {
            if (!renderer || !renderer.enabled || !renderer.gameObject.activeInHierarchy) return false;
            if (renderer.forceRenderingOff) return false;
            if (renderer.HasPropertyBlock()) return false;
            if (renderer.GetComponentInParent<LODGroup>()) return false;
            if (renderer.GetComponent<Cloth>()) return false;
            if (renderer.gameObject.GetComponents<Renderer>().Length > 1) return false;
            if (graph == null) return true;
            if (graph.IsProtected(renderer.gameObject, ProtectionScope.GameObjectActive)) return false;
            if (graph.IsProtected(renderer, ProtectionScope.RendererEnabled)) return false;
            if (graph.IsProtected(renderer, ProtectionScope.MeshGeometry)) return false;
            if (graph.IsProtected(renderer.transform, ProtectionScope.BoneTransform)) return false;
            if (graph.IsProtected(renderer.transform, ProtectionScope.PhysBone)) return false;
            if (graph.DynamicCoverExclusions.ContainsKey(renderer)) return false;
            if (graph.CanBecomeInactive(renderer.transform)) return false;
            if (graph.IsRendererMaterialAnimated(renderer)) return false;
            foreach (var material in renderer.sharedMaterials)
                if (material && graph.IsProtected(material, ProtectionScope.Material)) return false;
            return true;
        }

        private static MeshBuffer GetBuffer(Dictionary<Mesh, MeshBuffer> cache, Mesh mesh)
        {
            if (cache.TryGetValue(mesh, out var cached)) return cached;

            var buffer = new MeshBuffer
            {
                Mesh = mesh,
                Vertices = mesh.vertices,
                Normals = mesh.normals,
                Tangents = mesh.tangents,
                Colors = mesh.colors32
            };
            buffer.Uvs = new Vector2[UvChannelCount][];
            for (int channel = 0; channel < UvChannelCount; channel++)
                buffer.Uvs[channel] = SourceUv(mesh, channel);

            buffer.Triangles = new int[mesh.subMeshCount][];
            buffer.OnlyTriangles = mesh.subMeshCount > 0;
            for (int submesh = 0; submesh < mesh.subMeshCount; submesh++)
            {
                buffer.Triangles[submesh] = mesh.GetTriangles(submesh);
                if (mesh.GetTopology(submesh) != MeshTopology.Triangles) buffer.OnlyTriangles = false;
            }

            cache[mesh] = buffer;
            return buffer;
        }

        private static bool TryMergeGroup(GameObject workingRoot, List<Renderer> renderers,
            OptimizationConfig config, OptimizationReport report, AssetCloneRegistry registry,
            BindingRemapPlan plan, AvatarReferenceGraph graph, Dictionary<Mesh, MeshBuffer> buffers,
            SkinnedMeshMergeResult result)
        {
            var host = renderers[0];
            bool isSkinned = host is SkinnedMeshRenderer;
            var hostSkin = host as SkinnedMeshRenderer;
            var hostMeshRenderer = host as MeshRenderer;
            MeshFilter hostFilter = null;
            if (!isSkinned)
            {
                hostFilter = hostMeshRenderer ? hostMeshRenderer.GetComponent<MeshFilter>() : null;
                if (!hostFilter || !hostFilter.sharedMesh) return false;
            }

            var sources = new List<SourceEntry>(renderers.Count);
            foreach (var renderer in renderers)
            {
                SkinnedMeshRenderer skin = null;
                MeshRenderer meshRenderer = null;
                MeshFilter filter = null;
                Mesh mesh;
                if (isSkinned)
                {
                    skin = renderer as SkinnedMeshRenderer;
                    if (!skin || !skin.sharedMesh) return false;
                    mesh = skin.sharedMesh;
                }
                else
                {
                    meshRenderer = renderer as MeshRenderer;
                    filter = meshRenderer ? meshRenderer.GetComponent<MeshFilter>() : null;
                    if (!filter || !filter.sharedMesh) return false;
                    mesh = filter.sharedMesh;
                    if (mesh.blendShapeCount > 0) return false;
                }

                var entry = new SourceEntry
                {
                    Renderer = renderer,
                    Skinned = skin,
                    MeshRenderer = meshRenderer,
                    Filter = filter,
                    Mesh = mesh,
                    Path = StructureMeshUtility.AnimationPath(workingRoot.transform, renderer.transform)
                };
                entry.ToHost = host.transform.worldToLocalMatrix * renderer.transform.localToWorldMatrix;
                if (Mathf.Abs(entry.ToHost.determinant) < 1e-9f) return false;
                if (entry.ToHost.determinant < 0f) return false;
                entry.ToHostInverse = entry.ToHost.inverse;
                sources.Add(entry);
            }

            var hostPath = sources[0].Path;
            var mergedBounds = new Bounds();
            float sumVolume = 0f;
            bool boundsInitialized = false;
            foreach (var source in sources)
            {
                var transformedBounds = TransformBounds(source.Mesh.bounds, source.ToHost);
                if (!boundsInitialized)
                {
                    mergedBounds = transformedBounds;
                    boundsInitialized = true;
                }
                else
                {
                    mergedBounds.Encapsulate(transformedBounds);
                }
                sumVolume += VolumeOf(transformedBounds.size);
            }

            float mergedVolume = VolumeOf(mergedBounds.size);
            if (isSkinned && config.smrMergeMaxBoundsVolumeRatio > 0f &&
                mergedVolume > sumVolume * config.smrMergeMaxBoundsVolumeRatio)
            {
                report?.Add(OptimizationSeverity.Info, "SMR_MERGE_BOUNDS_REJECTED", host.name,
                    "Merged bounds volume exceeds the configured ratio.");
                return false;
            }

            foreach (var source in sources)
            {
                var buffer = GetBuffer(buffers, source.Mesh);
                if (!buffer.OnlyTriangles) return false;
                if (!HasMatchingVertexCounts(buffer)) return false;
                if (isSkinned && !ValidateSkinWeights(source.Skinned, buffer, out _)) return false;
                source.Buffer = buffer;
            }

            bool hasNormals = sources.All(s => HasVertexChannel(s.Buffer.Normals, s.Mesh.vertexCount));
            bool hasTangents = sources.All(s => HasVertexChannel(s.Buffer.Tangents, s.Mesh.vertexCount));
            bool hasColors = sources.Any(s => HasVertexChannel(s.Buffer.Colors, s.Mesh.vertexCount));
            var hasUv = new bool[UvChannelCount];
            for (int channel = 0; channel < UvChannelCount; channel++)
                hasUv[channel] = sources.Any(s => HasVertexChannel(s.Buffer.Uvs[channel], s.Mesh.vertexCount));

            var vertices = new List<Vector3>();
            var normals = new List<Vector3>();
            var tangents = new List<Vector4>();
            var uvs = new List<Vector2>[UvChannelCount];
            for (int channel = 0; channel < UvChannelCount; channel++)
                if (hasUv[channel]) uvs[channel] = new List<Vector2>();
            var colors = new List<Color32>();
            var boneWeights = new List<BoneWeight>();
            var mergedBones = new List<Transform>();
            var mergedBindposes = new List<Matrix4x4>();
            var boneMap = new Dictionary<Transform, List<int>>();

            var materials = new List<Material>();
            var materialMap = new Dictionary<Material, int>();
            int nullMaterialSlot = -1;
            var submeshIndices = new List<List<int>>();

            var mergedShapes = new List<MergedShapeEntry>();
            var mergedShapeNames = new Dictionary<string, MergedShapeEntry>(StringComparer.Ordinal);
            var mergedShapeWeights = new Dictionary<string, float>(StringComparer.Ordinal);
            var renamedShapes = new Dictionary<(string path, string name), string>();
            var materialSlotMaps = new List<(string path, int slot, string newPath, int newSlot)>();
            var targetWeights = new Dictionary<string, float>(StringComparer.Ordinal);

            foreach (var source in sources)
            {
                var mesh = source.Mesh;
                int offset = vertices.Count;

                var srcVertices = source.Buffer.Vertices;
                var srcNormals = source.Buffer.Normals;
                var srcTangents = source.Buffer.Tangents;
                var srcColors = source.Buffer.Colors;
                for (int i = 0; i < srcVertices.Length; i++)
                {
                    vertices.Add(source.ToHost.MultiplyPoint3x4(srcVertices[i]));
                    if (hasNormals)
                    {
                        if (srcNormals != null && i < srcNormals.Length)
                            normals.Add(source.ToHostInverse.transpose.MultiplyVector(srcNormals[i]).normalized);
                        else
                            normals.Add(Vector3.zero);
                    }
                    if (hasTangents)
                    {
                        if (srcTangents != null && i < srcTangents.Length)
                        {
                            var tangent = srcTangents[i];
                            var direction = source.ToHost
                                .MultiplyVector(new Vector3(tangent.x, tangent.y, tangent.z)).normalized;
                            tangents.Add(new Vector4(direction.x, direction.y, direction.z, tangent.w));
                        }
                        else
                        {
                            tangents.Add(Vector4.zero);
                        }
                    }
                    if (hasColors)
                        colors.Add(srcColors != null && i < srcColors.Length
                            ? srcColors[i]
                            : new Color32(255, 255, 255, 255));
                    for (int channel = 0; channel < UvChannelCount; channel++)
                    {
                        if (uvs[channel] == null) continue;
                        var channelUvs = source.Buffer.Uvs[channel];
                        uvs[channel].Add(channelUvs != null && i < channelUvs.Length ? channelUvs[i] : Vector2.zero);
                    }
                }

                if (isSkinned)
                {
                    source.Buffer.EnsureSkinning();
                    var srcBones = source.Skinned.bones ?? Array.Empty<Transform>();
                    var srcBindposes = source.Buffer.Bindposes ?? Array.Empty<Matrix4x4>();
                    var srcWeights = source.Buffer.BoneWeights;
                    for (int i = 0; i < mesh.vertexCount; i++)
                    {
                        BoneWeight weight = srcWeights != null && i < srcWeights.Length ? srcWeights[i] : default;
                        if (!RemapBoneWeights(weight, srcBones, srcBindposes, source.ToHostInverse,
                                boneMap, mergedBones, mergedBindposes, out var remapped))
                            return false;
                        boneWeights.Add(remapped);
                    }
                }

                var sharedMaterials = source.Renderer.sharedMaterials;
                for (int submesh = 0; submesh < mesh.subMeshCount; submesh++)
                {
                    var material = submesh < sharedMaterials.Length ? sharedMaterials[submesh] : null;
                    int slot;
                    if (material == null)
                    {
                        if (nullMaterialSlot < 0)
                        {
                            nullMaterialSlot = materials.Count;
                            materials.Add(null);
                            submeshIndices.Add(new List<int>());
                        }
                        slot = nullMaterialSlot;
                    }
                    else if (!materialMap.TryGetValue(material, out slot))
                    {
                        slot = materials.Count;
                        materialMap[material] = slot;
                        materials.Add(material);
                        submeshIndices.Add(new List<int>());
                    }

                    var triangles = source.Buffer.Triangles[submesh];
                    var target = submeshIndices[slot];
                    for (int i = 0; i < triangles.Length; i++)
                        target.Add(triangles[i] + offset);

                    if (source.Path != hostPath || submesh != slot)
                        materialSlotMaps.Add((source.Path, submesh, hostPath, slot));
                }

                if (!isSkinned) continue;

                source.FinalShapeNames = new string[mesh.blendShapeCount];
                for (int shapeIndex = 0; shapeIndex < mesh.blendShapeCount; shapeIndex++)
                {
                    var transformed = TransformShape(mesh, shapeIndex, source.ToHost, source.ToHostInverse);
                    string originalName = transformed.Name;
                    float weight = source.Skinned.GetBlendShapeWeight(shapeIndex);
                    if (mergedShapeNames.TryGetValue(originalName, out var existing))
                    {
                        bool sameWeight = mergedShapeWeights.TryGetValue(existing.Shape.Name, out float existingWeight) &&
                                          Mathf.Abs(existingWeight - weight) <= WeightTolerance;
                        bool shapeAnimated = IsShapeAnimated(graph, existing.OriginRenderer, existing.Shape.Name) ||
                                             IsShapeAnimated(graph, source.Skinned, originalName);
                        if (!shapeAnimated && sameWeight && StructureMeshUtility.ShapesEquivalent(existing.Shape, transformed))
                        {
                            source.FinalShapeNames[shapeIndex] = existing.Shape.Name;
                            continue;
                        }
                        string unique = MakeUniqueName(originalName, mergedShapeNames);
                        transformed.Name = unique;
                        renamedShapes[(source.Path, originalName)] = unique;
                    }

                    var entry = new MergedShapeEntry
                    {
                        Shape = transformed,
                        VertexOffset = offset,
                        OriginRenderer = source.Skinned
                    };
                    mergedShapes.Add(entry);
                    mergedShapeNames[transformed.Name] = entry;
                    mergedShapeWeights[transformed.Name] = weight;
                    source.FinalShapeNames[shapeIndex] = transformed.Name;
                }

                for (int shapeIndex = 0; shapeIndex < mesh.blendShapeCount; shapeIndex++)
                {
                    float weight = source.Skinned.GetBlendShapeWeight(shapeIndex);
                    if (Mathf.Abs(weight) <= WeightTolerance) continue;
                    string finalName = source.FinalShapeNames[shapeIndex];
                    if (!targetWeights.ContainsKey(finalName))
                        targetWeights[finalName] = weight;
                }
            }

            if (mergedShapeNames.Count > 0)
            {
                int mergedAway = sources.Sum(s => s.Mesh.blendShapeCount) - mergedShapes.Count;
                if (mergedAway > 0) result.ReducedBlendShapesMerged += mergedAway;
            }

            var mergedMesh = new Mesh
            {
                name = sources[0].Mesh.name + "_Merged",
                indexFormat = vertices.Count > 65000 ? IndexFormat.UInt32 : IndexFormat.UInt16
            };
            mergedMesh.SetVertices(vertices);
            if (hasNormals) mergedMesh.SetNormals(normals);
            if (hasTangents) mergedMesh.SetTangents(tangents);
            for (int channel = 0; channel < UvChannelCount; channel++)
                if (uvs[channel] != null) mergedMesh.SetUVs(channel, uvs[channel]);
            if (hasColors) mergedMesh.SetColors(colors);
            if (isSkinned && mergedBones.Count > 0)
            {
                mergedMesh.boneWeights = boneWeights.ToArray();
                mergedMesh.bindposes = mergedBindposes.ToArray();
            }
            mergedMesh.subMeshCount = materials.Count;
            for (int slot = 0; slot < submeshIndices.Count; slot++)
                mergedMesh.SetTriangles(submeshIndices[slot], slot, false);

            if (isSkinned)
            {
                foreach (var entry in mergedShapes)
                    StructureMeshUtility.AddShapeToMesh(mergedMesh, entry.Shape, entry.VertexOffset);
            }

            mergedMesh.RecalculateBounds();
            if (!OptimizationQualityGate.ValidateMesh(mergedMesh, out string reason))
            {
                UnityEngine.Object.DestroyImmediate(mergedMesh);
                report?.Add(OptimizationSeverity.Warning, "SMR_MERGE_GATE_REJECTED", host.name, reason);
                return false;
            }
            if (isSkinned && mergedBones.Count > 0 &&
                !OptimizationQualityGate.ValidateBoneWeights(mergedMesh, mergedBones.Count, out reason))
            {
                UnityEngine.Object.DestroyImmediate(mergedMesh);
                report?.Add(OptimizationSeverity.Warning, "SMR_MERGE_WEIGHTS_REJECTED", host.name, reason);
                return false;
            }

            int oldSlots = sources.Sum(s => s.Renderer.sharedMaterials.Length);
            if (plan != null)
            {
                foreach (var kv in renamedShapes)
                    plan.BlendShapeNameMap[kv.Key] = kv.Value;
                foreach (var entry in materialSlotMaps)
                    plan.MaterialSlotMap[(entry.path, entry.slot)] = (entry.newPath, entry.newSlot);
                foreach (var source in sources)
                    if (source.Path != hostPath)
                        plan.TransformPathMap[source.Path] = hostPath;
            }

            if (isSkinned)
            {
                hostSkin.bones = mergedBones.ToArray();
                hostSkin.sharedMesh = mergedMesh;
                hostSkin.localBounds = mergedMesh.bounds;
                hostSkin.sharedMaterials = materials.ToArray();
                for (int i = 0; i < mergedMesh.blendShapeCount; i++)
                    hostSkin.SetBlendShapeWeight(i, 0f);
                foreach (var kv in targetWeights)
                {
                    int index = mergedMesh.GetBlendShapeIndex(kv.Key);
                    if (index >= 0) hostSkin.SetBlendShapeWeight(index, kv.Value);
                }
            }
            else
            {
                hostFilter.sharedMesh = mergedMesh;
                hostMeshRenderer.localBounds = mergedMesh.bounds;
                hostMeshRenderer.sharedMaterials = materials.ToArray();
            }

            foreach (var source in sources)
            {
                registry?.RegisterClone(source.Mesh, mergedMesh);
                if (source.Renderer == host) continue;
                UnityEngine.Object.DestroyImmediate(source.Renderer);
                result.RemovedRenderers++;
            }

            int newSlots = materials.Count;
            if (newSlots < oldSlots)
                result.ReducedMaterialSlots += oldSlots - newSlots;

            report?.Add(OptimizationSeverity.Info, isSkinned ? "SMR_MERGED" : "MESH_MERGED", host.name,
                $"Merged {sources.Count} {(isSkinned ? "SkinnedMeshRenderers" : "MeshRenderers")} into one ({newSlots} material slots).");
            return true;
        }

        private static bool IsShapeAnimated(AvatarReferenceGraph graph, Renderer renderer, string shapeName)
        {
            return graph != null && renderer != null && graph.TryGetBlendShapeUsage(renderer, shapeName, out _);
        }

        private static bool HasVertexChannel<T>(T[] channel, int vertexCount) =>
            channel != null && channel.Length == vertexCount;

        private static bool HasMatchingVertexCounts(MeshBuffer buffer)
        {
            int vertexCount = buffer.Mesh.vertexCount;
            if (buffer.Vertices == null || buffer.Vertices.Length != vertexCount) return false;
            for (int submesh = 0; submesh < buffer.Triangles.Length; submesh++)
            {
                var triangles = buffer.Triangles[submesh];
                if (triangles == null) return false;
                for (int i = 0; i < triangles.Length; i++)
                    if (triangles[i] < 0 || triangles[i] >= vertexCount) return false;
            }
            return true;
        }

        private static bool ValidateSkinWeights(SkinnedMeshRenderer skin, MeshBuffer buffer, out string reason)
        {
            var bones = skin.bones;
            buffer.EnsureSkinning();
            var weights = buffer.BoneWeights;
            if (bones == null || bones.Length == 0)
            {
                if (weights != null)
                {
                    foreach (var weight in weights)
                    {
                        if (weight.weight0 > 0f || weight.weight1 > 0f || weight.weight2 > 0f ||
                            weight.weight3 > 0f)
                        {
                            reason = $"Mesh {buffer.Mesh.name} has skin weights but no bones.";
                            return false;
                        }
                    }
                }
                reason = null;
                return true;
            }

            if (weights == null || weights.Length != buffer.Mesh.vertexCount)
            {
                reason = $"Mesh {buffer.Mesh.name} has {weights?.Length ?? 0} bone weights for {buffer.Mesh.vertexCount} vertices.";
                return false;
            }

            for (int i = 0; i < weights.Length; i++)
            {
                var weight = weights[i];
                if (!IsFinite(weight.weight0) || !IsFinite(weight.weight1) ||
                    !IsFinite(weight.weight2) || !IsFinite(weight.weight3))
                {
                    reason = $"Mesh {buffer.Mesh.name} contains a non-finite bone weight at vertex {i}.";
                    return false;
                }
                if (weight.weight0 < -1e-4f || weight.weight1 < -1e-4f ||
                    weight.weight2 < -1e-4f || weight.weight3 < -1e-4f)
                {
                    reason = $"Mesh {buffer.Mesh.name} contains a negative bone weight at vertex {i}.";
                    return false;
                }
                if (weight.weight0 > 0f && (uint)weight.boneIndex0 >= (uint)bones.Length)
                {
                    reason = $"Mesh {buffer.Mesh.name} references bone index {weight.boneIndex0} at vertex {i} (boneCount={bones.Length}).";
                    return false;
                }
                if (weight.weight1 > 0f && (uint)weight.boneIndex1 >= (uint)bones.Length)
                {
                    reason = $"Mesh {buffer.Mesh.name} references bone index {weight.boneIndex1} at vertex {i} (boneCount={bones.Length}).";
                    return false;
                }
                if (weight.weight2 > 0f && (uint)weight.boneIndex2 >= (uint)bones.Length)
                {
                    reason = $"Mesh {buffer.Mesh.name} references bone index {weight.boneIndex2} at vertex {i} (boneCount={bones.Length}).";
                    return false;
                }
                if (weight.weight3 > 0f && (uint)weight.boneIndex3 >= (uint)bones.Length)
                {
                    reason = $"Mesh {buffer.Mesh.name} references bone index {weight.boneIndex3} at vertex {i} (boneCount={bones.Length}).";
                    return false;
                }
            }

            reason = null;
            return true;
        }

        private static bool IsFinite(float value) => !float.IsNaN(value) && !float.IsInfinity(value);

        private static bool RemapBoneWeights(BoneWeight weight, Transform[] sourceBones,
            Matrix4x4[] sourceBindposes, Matrix4x4 toHostInverse,
            Dictionary<Transform, List<int>> boneMap, List<Transform> mergedBones,
            List<Matrix4x4> mergedBindposes, out BoneWeight remapped)
        {
            remapped = weight;
            remapped.boneIndex0 = RemapBoneIndex(weight.boneIndex0, weight.weight0, sourceBones,
                sourceBindposes, toHostInverse, boneMap, mergedBones, mergedBindposes);
            remapped.boneIndex1 = RemapBoneIndex(weight.boneIndex1, weight.weight1, sourceBones,
                sourceBindposes, toHostInverse, boneMap, mergedBones, mergedBindposes);
            remapped.boneIndex2 = RemapBoneIndex(weight.boneIndex2, weight.weight2, sourceBones,
                sourceBindposes, toHostInverse, boneMap, mergedBones, mergedBindposes);
            remapped.boneIndex3 = RemapBoneIndex(weight.boneIndex3, weight.weight3, sourceBones,
                sourceBindposes, toHostInverse, boneMap, mergedBones, mergedBindposes);
            return remapped.boneIndex0 >= 0 && remapped.boneIndex1 >= 0 &&
                   remapped.boneIndex2 >= 0 && remapped.boneIndex3 >= 0;
        }

        private static int RemapBoneIndex(int sourceIndex, float weight, Transform[] sourceBones,
            Matrix4x4[] sourceBindposes, Matrix4x4 toHostInverse,
            Dictionary<Transform, List<int>> boneMap, List<Transform> mergedBones,
            List<Matrix4x4> mergedBindposes)
        {
            if (weight <= 0f) return 0;
            if (sourceIndex < 0 || sourceIndex >= sourceBones.Length) return -1;
            var bone = sourceBones[sourceIndex];
            if (!bone) return -1;

            Matrix4x4 bindpose = sourceIndex < sourceBindposes.Length
                ? sourceBindposes[sourceIndex] * toHostInverse
                : toHostInverse;
            if (boneMap.TryGetValue(bone, out var indices))
            {
                for (int i = 0; i < indices.Count; i++)
                {
                    int candidate = indices[i];
                    if (MatricesApproximatelyEqual(mergedBindposes[candidate], bindpose))
                        return candidate;
                }
            }
            else
            {
                indices = new List<int>();
                boneMap[bone] = indices;
            }

            int index = mergedBones.Count;
            boneMap[bone].Add(index);
            mergedBones.Add(bone);
            mergedBindposes.Add(bindpose);
            return index;
        }

        private static bool MatricesApproximatelyEqual(Matrix4x4 a, Matrix4x4 b)
        {
            for (int i = 0; i < 16; i++)
                if (Mathf.Abs(a[i] - b[i]) > BindPoseTolerance) return false;
            return true;
        }

        private static bool IsTransparent(Renderer renderer)
        {
            foreach (var material in renderer.sharedMaterials)
            {
                if (!material) continue;
                if (material.renderQueue >= 3000) return true;
                if (material.HasProperty("_Surface") && material.GetFloat("_Surface") > 0.5f) return true;
                if (material.HasProperty("_Mode") && material.GetFloat("_Mode") >= 2f) return true;
            }
            return false;
        }

        private static Vector2[] SourceUv(Mesh mesh, int channel)
        {
            switch (channel)
            {
                case 0: return mesh.uv;
                case 1: return mesh.uv2;
                case 2: return mesh.uv3;
                case 3: return mesh.uv4;
                case 4: return mesh.uv5;
                case 5: return mesh.uv6;
                case 6: return mesh.uv7;
                default: return mesh.uv8;
            }
        }

        private static float VolumeOf(Vector3 size)
        {
            const float minimumExtent = 1e-4f;
            return Mathf.Abs(Mathf.Max(size.x, minimumExtent) *
                             Mathf.Max(size.y, minimumExtent) *
                             Mathf.Max(size.z, minimumExtent));
        }

        private static Bounds TransformBounds(Bounds bounds, Matrix4x4 matrix)
        {
            var center = matrix.MultiplyPoint3x4(bounds.center);
            var extents = bounds.extents;
            var axisX = matrix.MultiplyVector(new Vector3(extents.x, 0f, 0f));
            var axisY = matrix.MultiplyVector(new Vector3(0f, extents.y, 0f));
            var axisZ = matrix.MultiplyVector(new Vector3(0f, 0f, extents.z));
            var worldExtents = new Vector3(
                Mathf.Abs(axisX.x) + Mathf.Abs(axisY.x) + Mathf.Abs(axisZ.x),
                Mathf.Abs(axisX.y) + Mathf.Abs(axisY.y) + Mathf.Abs(axisZ.y),
                Mathf.Abs(axisX.z) + Mathf.Abs(axisY.z) + Mathf.Abs(axisZ.z));
            return new Bounds(center, worldExtents * 2f);
        }

        private static StructureShape TransformShape(Mesh mesh, int shapeIndex, Matrix4x4 toHost,
            Matrix4x4 toHostInverse)
        {
            var shape = new StructureShape { Name = mesh.GetBlendShapeName(shapeIndex) };
            int frameCount = mesh.GetBlendShapeFrameCount(shapeIndex);
            var normalMatrix = toHostInverse.transpose;
            for (int frameIndex = 0; frameIndex < frameCount; frameIndex++)
            {
                var dv = new Vector3[mesh.vertexCount];
                var dn = new Vector3[mesh.vertexCount];
                var dt = new Vector3[mesh.vertexCount];
                mesh.GetBlendShapeFrameVertices(shapeIndex, frameIndex, dv, dn, dt);
                for (int i = 0; i < dv.Length; i++)
                {
                    dv[i] = toHost.MultiplyVector(dv[i]);
                    dn[i] = normalMatrix.MultiplyVector(dn[i]);
                    dt[i] = toHost.MultiplyVector(dt[i]);
                }
                shape.Frames.Add(new StructureShapeFrame
                {
                    Weight = mesh.GetBlendShapeFrameWeight(shapeIndex, frameIndex),
                    DeltaVertices = dv,
                    DeltaNormals = dn,
                    DeltaTangents = dt
                });
            }
            return shape;
        }

        private static string MakeUniqueName(string baseName, Dictionary<string, MergedShapeEntry> used)
        {
            if (!used.ContainsKey(baseName)) return baseName;
            for (int i = 1; i < 10000; i++)
            {
                string candidate = baseName + "_" + i;
                if (!used.ContainsKey(candidate)) return candidate;
            }
            return baseName + "_" + Guid.NewGuid().ToString("N");
        }
    }
}
