using System;
using System.Collections.Generic;
using UnityEngine;
using UnityEngine.Rendering;

namespace SHIKI.AvatarOptimization
{
    public static class CorePhysicsConstants
    {
        public const string VrcPhysBoneSimpleName = "VRCPhysBone";
        public const string VrcPhysBoneColliderSimpleName = "VRCPhysBoneCollider";
        public const string PortableDynamicBoneFullName = "AvatarTransmute.PortableDynamicBone";
    }

    public readonly struct RenderMetricsSnapshot
    {
        public readonly long Triangles;
        public readonly int Bones;

        public RenderMetricsSnapshot(long triangles, int bones)
        {
            Triangles = triangles;
            Bones = bones;
        }
    }

    public static class CoreAvatarAnalyzer
    {
        public static RenderMetricsSnapshot MeasureRenderMetrics(GameObject root)
        {
            if (!root) throw new ArgumentNullException(nameof(root));
            long triangles = 0;
            var bones = new HashSet<Transform>();
            foreach (var renderer in root.GetComponentsInChildren<Renderer>(true))
            {
                if (!IsActiveRenderer(renderer)) continue;
                var mesh = MeshOf(renderer);
                if (!mesh) continue;

                triangles += CountMeshTriangles(mesh);
                if (renderer is SkinnedMeshRenderer skinned && skinned.bones != null)
                {
                    foreach (var bone in skinned.bones)
                        if (bone) bones.Add(bone);
                }
            }

            return new RenderMetricsSnapshot(triangles, bones.Count);
        }

        public static bool IsActiveRenderer(Renderer renderer)
        {
            return renderer && renderer.enabled && renderer.gameObject.activeInHierarchy;
        }

        public static long CountMeshTriangles(Mesh mesh)
        {
            if (!mesh) return 0;
            long triangles = 0;
            for (int s = 0; s < mesh.subMeshCount; s++)
            {
                if (mesh.GetTopology(s) == MeshTopology.Triangles)
                    triangles += (long)mesh.GetIndexCount(s) / 3;
            }

            return triangles;
        }

        public static AvatarMetricsSnapshot Analyze(GameObject root, OptimizationReport report = null)
        {
            if (!root) throw new ArgumentNullException(nameof(root));
            var accumulator = new MetricsAccumulator(root.name);

            foreach (var renderer in root.GetComponentsInChildren<Renderer>(true))
            {
                if (!IsActiveRenderer(renderer)) continue;
                var mesh = MeshOf(renderer);
                if (!mesh) continue;

                var materials = renderer.sharedMaterials ?? Array.Empty<Material>();
                accumulator.AddRenderer(renderer, mesh, materials);

                var path = HierarchyId.Label(root.transform, renderer.transform);
                if (!mesh.isReadable)
                    report?.Add(OptimizationSeverity.Warning, "MESH_NOT_READABLE", path,
                        "Read/Writeが無効です。メッシュ編集には有効化が必要です。");

                foreach (var mat in materials)
                    accumulator.AddMaterial(mat, path, report);
            }

            foreach (var t in root.GetComponentsInChildren<Transform>(true))
                accumulator.AddTransform(t, root, report);

            accumulator.Finish();
            return accumulator.Snapshot;
        }

        public static MetricsScan CreateScan(GameObject root, OptimizationReport report = null)
        {
            return new MetricsScan(root, report);
        }

        public sealed class MetricsScan
        {
            private readonly GameObject root;
            private readonly OptimizationReport report;
            private readonly MetricsAccumulator accumulator;
            private Renderer[] renderers;
            private Transform[] transforms;
            private Material[] currentMaterials;
            private int rendererIndex;
            private int materialIndex;
            private int transformIndex;
            private string currentPath;

            internal MetricsScan(GameObject root, OptimizationReport report)
            {
                this.root = root != null ? root : throw new ArgumentNullException(nameof(root));
                this.report = report;
                accumulator = new MetricsAccumulator(root.name);
            }

            public bool IsComplete { get; private set; }
            public bool IsCancelled { get; private set; }
            public AvatarMetricsSnapshot Snapshot { get; private set; }

            public void Cancel()
            {
                if (IsComplete) return;
                IsCancelled = true;
                renderers = null;
                transforms = null;
                currentMaterials = null;
                Snapshot = null;
            }

            public bool Step(int rendererBudget = 8, int materialBudget = 16, int transformBudget = 64)
            {
                if (IsComplete || IsCancelled) return true;
                if (renderers == null)
                {
                    if (!root)
                    {
                        IsCancelled = true;
                        return true;
                    }
                    renderers = root.GetComponentsInChildren<Renderer>(true);
                    transforms = root.GetComponentsInChildren<Transform>(true);
                }

                int rendererQuota = Math.Max(1, rendererBudget);
                int materialQuota = Math.Max(1, materialBudget);
                int transformQuota = Math.Max(1, transformBudget);

                while (rendererIndex < renderers.Length)
                {
                    if (currentMaterials == null)
                    {
                        if (rendererQuota <= 0) return false;
                        rendererQuota--;
                        if (!OpenRenderer(renderers[rendererIndex], out currentMaterials))
                        {
                            rendererIndex++;
                            continue;
                        }
                    }

                    while (materialIndex < currentMaterials.Length)
                    {
                        if (materialQuota <= 0) return false;
                        accumulator.AddMaterial(currentMaterials[materialIndex], currentPath, report);
                        materialIndex++;
                        materialQuota--;
                    }

                    currentMaterials = null;
                    materialIndex = 0;
                    rendererIndex++;
                }

                while (transformIndex < transforms.Length)
                {
                    if (transformQuota <= 0) return false;
                    accumulator.AddTransform(transforms[transformIndex], root, report);
                    transformIndex++;
                    transformQuota--;
                }

                accumulator.Finish();
                Snapshot = accumulator.Snapshot;
                IsComplete = true;
                renderers = null;
                transforms = null;
                return true;
            }

            private bool OpenRenderer(Renderer renderer, out Material[] materials)
            {
                materials = null;
                if (!IsActiveRenderer(renderer)) return false;
                var mesh = MeshOf(renderer);
                if (!mesh) return false;
                materials = renderer.sharedMaterials ?? Array.Empty<Material>();
                accumulator.AddRenderer(renderer, mesh, materials);
                currentPath = HierarchyId.Label(root.transform, renderer.transform);
                if (!mesh.isReadable)
                    report?.Add(OptimizationSeverity.Warning, "MESH_NOT_READABLE", currentPath,
                        "Read/Writeが無効です。メッシュ編集には有効化が必要です。");
                return true;
            }
        }

        private sealed class MetricsAccumulator
        {
            public readonly AvatarMetricsSnapshot Snapshot;
            private readonly HashSet<Material> materials = new HashSet<Material>();
            private readonly HashSet<Texture> textures = new HashSet<Texture>();
            private readonly HashSet<Transform> bones = new HashSet<Transform>();
            private readonly HashSet<Transform> affectedTransforms = new HashSet<Transform>();

            public MetricsAccumulator(string avatarName)
            {
                Snapshot = new AvatarMetricsSnapshot { avatarName = avatarName ?? "" };
            }

            public void AddRenderer(Renderer renderer, Mesh mesh, Material[] rendererMaterials)
            {
                Snapshot.renderers++;
                if (renderer is SkinnedMeshRenderer) Snapshot.skinnedMeshRenderers++;
                else if (renderer is MeshRenderer) Snapshot.meshRenderers++;

                Snapshot.vertices += mesh.vertexCount;
                Snapshot.blendShapes += mesh.blendShapeCount;
                Snapshot.triangles += CountMeshTriangles(mesh);
                Snapshot.materialSlots += rendererMaterials.Length;

                if (renderer is SkinnedMeshRenderer skinned && skinned.bones != null)
                {
                    foreach (var bone in skinned.bones)
                        if (bone) bones.Add(bone);
                }
            }

            public void AddMaterial(Material material, string path, OptimizationReport report)
            {
                if (!material)
                {
                    report?.Add(OptimizationSeverity.Warning, "NULL_MATERIAL", path, "未設定のマテリアルがあります。");
                    return;
                }
                materials.Add(material);
                foreach (var property in material.GetTexturePropertyNames())
                {
                    var texture = material.GetTexture(property);
                    if (texture) textures.Add(texture);
                }
            }

            public void AddTransform(Transform transform, GameObject root, OptimizationReport report)
            {
                if (!transform) return;
                foreach (var component in transform.GetComponents<Component>())
                {
                    if (!component)
                    {
                        report?.Add(OptimizationSeverity.Error, "MISSING_SCRIPT",
                            HierarchyId.Label(root.transform, transform), "Missing Scriptを修復してください。");
                        continue;
                    }
                    var typeName = component.GetType().FullName ?? component.GetType().Name;
                    if ((component.GetType().Name == CorePhysicsConstants.VrcPhysBoneSimpleName ||
                         typeName == CorePhysicsConstants.PortableDynamicBoneFullName) && IsEnabled(component))
                    {
                        Snapshot.physBones++;
                        foreach (var child in transform.GetComponentsInChildren<Transform>(true))
                            if (child) affectedTransforms.Add(child);
                    }
                    else if (component.GetType().Name == CorePhysicsConstants.VrcPhysBoneColliderSimpleName &&
                             IsEnabled(component))
                    {
                        Snapshot.colliders++;
                    }
                }
            }

            public void Finish()
            {
                Snapshot.materials = materials.Count;
                Snapshot.bones = bones.Count;
                Snapshot.affectedTransforms = affectedTransforms.Count;
                foreach (var texture in textures)
                {
                    Snapshot.textureBytesEstimate +=
                        (long)texture.width * texture.height * 4 * (texture.mipmapCount > 1 ? 4 : 3) / 3;
                }
            }
        }

        public static bool IsEnabled(Component c)
        {
            return c && c.gameObject.activeInHierarchy && (!(c is Behaviour b) || b.enabled);
        }

        public static Mesh MeshOf(Renderer r)
        {
            if (r is SkinnedMeshRenderer s) return s.sharedMesh;
            if (r is MeshRenderer && r.TryGetComponent<MeshFilter>(out var mf)) return mf.sharedMesh;
            return null;
        }

        public static void SetMesh(Renderer r, Mesh mesh)
        {
            if (r is SkinnedMeshRenderer s)
            {
                var previous = s.sharedMesh;
                var weightsByName = new Dictionary<string, float>();
                if (previous)
                    for (int i = 0; i < previous.blendShapeCount; i++)
                        weightsByName[previous.GetBlendShapeName(i)] = s.GetBlendShapeWeight(i);
                s.sharedMesh = mesh;
                if (mesh)
                {
                    for (int i = 0; i < mesh.blendShapeCount; i++) s.SetBlendShapeWeight(i, 0f);
                    for (int i = 0; i < mesh.blendShapeCount; i++)
                        if (weightsByName.TryGetValue(mesh.GetBlendShapeName(i), out var w))
                            s.SetBlendShapeWeight(i, w);
                }
            }
            else if (r is MeshRenderer)
            {
                var filter = r.GetComponent<MeshFilter>();
                if (filter) filter.sharedMesh = mesh;
            }
        }
    }
}
