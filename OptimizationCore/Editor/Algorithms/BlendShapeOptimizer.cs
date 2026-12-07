using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using SHIKI.AvatarOptimization.Pipeline;
using SHIKI.AvatarOptimization.Safety;
using SHIKI.AvatarOptimization.Safety.Animation;
using UnityEngine;

namespace SHIKI.AvatarOptimization.Algorithms
{
    public sealed class BlendShapeOptimizeResult
    {
        public int RemovedZeroDelta;
        public int RemovedUnused;
        public int Frozen;
        public int Merged;
        public int Protected;

        public bool Changed => RemovedZeroDelta > 0 || RemovedUnused > 0 || Frozen > 0 || Merged > 0;
    }

    public static class BlendShapeOptimizer
    {
        private const float WeightTolerance = 1e-3f;
        private const int ReportNameLimit = 30;

        public static BlendShapeOptimizeResult Optimize(GameObject workingRoot, AvatarReferenceGraph graph,
            OptimizationConfig config, OptimizationReport report, AssetCloneRegistry registry, BindingRemapPlan plan)
        {
            var result = new BlendShapeOptimizeResult();
            if (!workingRoot || config == null || !config.optimizeBlendShapes) return result;

            if (config.conservativeReferenceProtection && graph != null && graph.UnresolvedEntries.Count > 0)
            {
                report?.Add(OptimizationSeverity.Info, "BLENDSHAPE_UNKNOWN_REFERENCES", workingRoot.name,
                    "Unresolved animation references exist; BlendShape optimization was skipped conservatively.");
                return result;
            }

            var evidence = BlendShapeReferenceEvidence.Collect(workingRoot);
            if (evidence.VrmExpressionScanFailed)
            {
                report?.Add(OptimizationSeverity.Info, "BLENDSHAPE_VRM_PRESERVED", workingRoot.name,
                    "VRM expression references could not be resolved safely; BlendShape optimization was skipped conservatively.");
                return result;
            }

            var groups = workingRoot.GetComponentsInChildren<SkinnedMeshRenderer>(true)
                .Where(skin => skin && skin.sharedMesh)
                .GroupBy(skin => skin.sharedMesh);

            foreach (var group in groups)
            {
                var mesh = group.Key;
                if (!mesh || !mesh.isReadable || mesh.vertexCount == 0 || mesh.blendShapeCount == 0) continue;
                if (!OptimizationQualityGate.ValidateMesh(mesh, out _)) continue;

                var renderers = group.ToList();
                bool protectedGroup = renderers.Any(skin =>
                    graph != null &&
                    (graph.IsProtected(skin, ProtectionScope.MeshGeometry) ||
                     graph.IsProtected(skin, ProtectionScope.BlendShape) ||
                     graph.IsProtected(skin, ProtectionScope.RendererEnabled) ||
                     graph.IsProtected(skin.gameObject, ProtectionScope.GameObjectActive) ||
                     graph.CanBecomeActive(skin.transform) ||
                     graph.CanBecomeInactive(skin.transform)));
                if (protectedGroup)
                {
                    report?.Add(OptimizationSeverity.Info, "BLENDSHAPE_GROUP_PROTECTED", mesh.name,
                        "Kept all BlendShapes because the renderer or its GameObject is protected by the reference graph.");
                    continue;
                }

                var shapes = StructureMeshUtility.LoadBlendShapes(mesh);
                if (shapes == null || shapes.Count == 0) continue;

                if (HasDuplicateNames(shapes))
                {
                    report?.Add(OptimizationSeverity.Info, "BLENDSHAPE_DUPLICATE_NAMES", mesh.name,
                        "Kept all BlendShapes because duplicate BlendShape names make removal/merge ambiguous.");
                    continue;
                }

                if (evidence.ExternallyReferencedMeshes.Contains(mesh))
                {
                    report?.Add(OptimizationSeverity.Info, "BLENDSHAPE_MESH_REFERENCED", mesh.name,
                        "Kept all BlendShapes because another component references this mesh directly.");
                    continue;
                }

                if (renderers.Any(skin => evidence.ExternallyReferencedRenderers.Contains(skin)))
                {
                    report?.Add(OptimizationSeverity.Info, "BLENDSHAPE_RENDERER_REFERENCED", mesh.name,
                        "Kept all BlendShapes because another component references this renderer.");
                    continue;
                }

                int highestVrmIndex = -1;
                foreach (var skin in renderers)
                {
                    if (evidence.TryGetVrmHighestReferencedIndex(skin, out int index) && index > highestVrmIndex)
                        highestVrmIndex = index;
                }
                if (highestVrmIndex >= 0)
                {
                    report?.Add(OptimizationSeverity.Info, "BLENDSHAPE_VRM_INDEX_PROTECTED", mesh.name,
                        $"Kept BlendShape indices 0-{Mathf.Min(highestVrmIndex, shapes.Count - 1)} " +
                        "because VRM expression clips reference them; " +
                        "unreferenced trailing shapes may still be optimized.");
                }

                var paths = new Dictionary<SkinnedMeshRenderer, string>();
                foreach (var skin in renderers)
                    paths[skin] = StructureMeshUtility.AnimationPath(workingRoot.transform, skin.transform);

                int shapeCount = shapes.Count;
                var currentWeights = new float[renderers.Count][];
                for (int rendererIndex = 0; rendererIndex < renderers.Count; rendererIndex++)
                {
                    currentWeights[rendererIndex] = new float[shapeCount];
                    for (int shapeIndex = 0; shapeIndex < shapeCount; shapeIndex++)
                        currentWeights[rendererIndex][shapeIndex] = renderers[rendererIndex].GetBlendShapeWeight(shapeIndex);
                }

                var protectedShapes = new bool[shapeCount];
                var freezeCandidates = new bool[shapeCount];
                var freezeWeights = new float[shapeCount];
                var removeCandidates = new bool[shapeCount];
                var unusedCandidates = new bool[shapeCount];
                int protectedAnimated = 0;
                int protectedReferenced = 0;
                int protectedInconsistent = 0;
                int protectedUnverified = 0;
                int protectedVrm = 0;

                for (int shapeIndex = 0; shapeIndex < shapeCount; shapeIndex++)
                {
                    string name = shapes[shapeIndex].Name;
                    bool dynamicAnimated = false;
                    bool externallyProtected = false;
                    bool constantAnimated = false;
                    float constantWeight = 0f;
                    bool weightsConsistent = true;
                    float referenceWeight = 0f;
                    bool hasReferenceWeight = false;
                    bool allZero = true;

                    for (int rendererIndex = 0; rendererIndex < renderers.Count; rendererIndex++)
                    {
                        var skin = renderers[rendererIndex];
                        float current = currentWeights[rendererIndex][shapeIndex];
                        if (Mathf.Abs(current) > WeightTolerance) allZero = false;

                        float weight;
                        if (graph != null && graph.TryGetBlendShapeUsage(skin, name, out var usage))
                        {
                            if (!usage.IsConstant)
                            {
                                dynamicAnimated = true;
                                weight = current;
                            }
                            else
                            {
                                constantAnimated = true;
                                constantWeight = usage.MaxValue;
                                weight = usage.MaxValue;
                            }
                        }
                        else
                        {
                            if (graph != null && graph.IsBlendShapeAnimated(name))
                                externallyProtected = true;
                            weight = current;
                        }

                        if (!hasReferenceWeight)
                        {
                            referenceWeight = weight;
                            hasReferenceWeight = true;
                        }
                        else if (Mathf.Abs(referenceWeight - weight) > WeightTolerance)
                        {
                            weightsConsistent = false;
                        }
                    }

                    if (dynamicAnimated || externallyProtected)
                    {
                        protectedShapes[shapeIndex] = true;
                        protectedAnimated++;
                        continue;
                    }

                    if (evidence.SerializedStrings.Contains(name))
                    {
                        protectedShapes[shapeIndex] = true;
                        protectedReferenced++;
                        continue;
                    }

                    if (shapeIndex <= highestVrmIndex)
                    {
                        protectedShapes[shapeIndex] = true;
                        protectedVrm++;
                        continue;
                    }

                    if (config.removeZeroDeltaBlendShapes && !constantAnimated &&
                        StructureMeshUtility.IsZeroDelta(shapes[shapeIndex]))
                    {
                        removeCandidates[shapeIndex] = true;
                        continue;
                    }

                    if (config.removeZeroDeltaBlendShapes && !constantAnimated &&
                        evidence.HasAnimationSource && graph != null && allZero)
                    {
                        unusedCandidates[shapeIndex] = true;
                        continue;
                    }

                    float freezeWeight = constantAnimated ? constantWeight : referenceWeight;
                    if (config.freezeConstantBlendShapes &&
                        (freezeWeight > 0f || constantAnimated) &&
                        weightsConsistent)
                    {
                        freezeCandidates[shapeIndex] = true;
                        freezeWeights[shapeIndex] = freezeWeight;
                    }
                    else if (constantAnimated && !weightsConsistent)
                    {
                        protectedShapes[shapeIndex] = true;
                        protectedInconsistent++;
                    }
                    else if (!constantAnimated && referenceWeight > 0f && !weightsConsistent)
                    {
                        protectedShapes[shapeIndex] = true;
                        protectedInconsistent++;
                    }
                    else if (!constantAnimated && (graph == null || !evidence.HasAnimationSource))
                    {
                        protectedUnverified++;
                    }
                }

                var mergeInto = Enumerable.Repeat(-1, shapeCount).ToArray();
                if (config.mergeEquivalentBlendShapes)
                {
                    for (int i = 0; i < shapeCount; i++)
                    {
                        if (protectedShapes[i] || removeCandidates[i] || unusedCandidates[i] ||
                            freezeCandidates[i] || mergeInto[i] >= 0)
                            continue;
                        for (int j = i + 1; j < shapeCount; j++)
                        {
                            if (protectedShapes[j] || removeCandidates[j] || unusedCandidates[j] ||
                                freezeCandidates[j] || mergeInto[j] >= 0)
                                continue;
                            if (!StructureMeshUtility.ShapesEquivalent(shapes[i], shapes[j])) continue;
                            bool bothInactive = true;
                            for (int rendererIndex = 0; rendererIndex < renderers.Count; rendererIndex++)
                            {
                                if (Mathf.Abs(currentWeights[rendererIndex][i]) > WeightTolerance ||
                                    Mathf.Abs(currentWeights[rendererIndex][j]) > WeightTolerance)
                                {
                                    bothInactive = false;
                                    break;
                                }
                            }
                            if (!bothInactive) continue;
                            mergeInto[j] = i;
                        }
                    }
                }

                int removed = removeCandidates.Count(x => x);
                int unused = unusedCandidates.Count(x => x);
                int frozen = freezeCandidates.Count(x => x);
                int merged = mergeInto.Count(x => x >= 0);
                int kept = shapeCount - removed - unused - frozen - merged;
                result.Protected += protectedAnimated + protectedReferenced + protectedInconsistent +
                                    protectedUnverified + protectedVrm;
                if (removed == 0 && unused == 0 && frozen == 0 && merged == 0)
                {
                    if (protectedAnimated + protectedReferenced + protectedInconsistent +
                        protectedUnverified + protectedVrm > 0)
                    {
                        report?.Add(OptimizationSeverity.Info, "BLENDSHAPE_PROTECTED", mesh.name,
                            $"Kept {shapeCount} BlendShapes (animated {protectedAnimated}, " +
                            $"referenced {protectedReferenced}, inconsistent {protectedInconsistent}, " +
                            $"unverified {protectedUnverified}, vrm-index {protectedVrm}).");
                    }
                    continue;
                }

                var vertices = mesh.vertices;
                var normals = mesh.normals;
                if (normals != null && normals.Length != vertices.Length) normals = null;
                var tangents = mesh.tangents;
                if (tangents != null && tangents.Length != vertices.Length) tangents = null;

                for (int shapeIndex = 0; shapeIndex < shapeCount; shapeIndex++)
                {
                    if (!freezeCandidates[shapeIndex]) continue;
                    StructureMeshUtility.EvaluateShapeDelta(shapes[shapeIndex], freezeWeights[shapeIndex],
                        vertices, normals, tangents);
                }

                var optimized = StructureMeshUtility.CreateBaseMesh(mesh, vertices, normals, tangents,
                    mesh.name + "_Optimized");
                if (!optimized)
                {
                    report?.Add(OptimizationSeverity.Warning, "BLENDSHAPE_CLONE_FAILED", mesh.name,
                        "Failed to create a cloned mesh for BlendShape optimization.");
                    continue;
                }

                for (int shapeIndex = 0; shapeIndex < shapeCount; shapeIndex++)
                {
                    if (removeCandidates[shapeIndex] || unusedCandidates[shapeIndex] ||
                        freezeCandidates[shapeIndex] || mergeInto[shapeIndex] >= 0)
                        continue;
                    StructureMeshUtility.AddShapeToMesh(optimized, shapes[shapeIndex]);
                }

                optimized.RecalculateBounds();
                if (!OptimizationQualityGate.ValidateMesh(optimized, out string reason))
                {
                    UnityEngine.Object.DestroyImmediate(optimized);
                    report?.Add(OptimizationSeverity.Warning, "BLENDSHAPE_GATE_REJECTED", mesh.name, reason);
                    continue;
                }

                if (plan != null)
                {
                    for (int shapeIndex = 0; shapeIndex < shapeCount; shapeIndex++)
                    {
                        int target = mergeInto[shapeIndex];
                        if (target < 0) continue;
                        string newName = shapes[target].Name;
                        foreach (var skin in renderers)
                            plan.BlendShapeNameMap[(paths[skin], shapes[shapeIndex].Name)] = newName;
                    }
                }

                registry?.RegisterClone(mesh, optimized);
                for (int rendererIndex = 0; rendererIndex < renderers.Count; rendererIndex++)
                {
                    var skin = renderers[rendererIndex];
                    CoreAvatarAnalyzer.SetMesh(skin, optimized);
                    RestoreWeights(skin, optimized, shapes, currentWeights[rendererIndex],
                        removeCandidates, unusedCandidates, freezeCandidates, mergeInto);
                }

                result.RemovedZeroDelta += removed;
                result.RemovedUnused += unused;
                result.Frozen += frozen;
                result.Merged += merged;

                report?.Add(OptimizationSeverity.Info, "BLENDSHAPE_OPTIMIZED", mesh.name,
                    $"Removed {removed} zero-delta, {unused} unused; froze {frozen}; merged {merged}; " +
                    $"kept {kept} (animated {protectedAnimated}, referenced {protectedReferenced}, " +
                    $"inconsistent {protectedInconsistent}, unverified {protectedUnverified}, " +
                    $"vrm-index {protectedVrm}).");

                if (unused > 0)
                {
                    var names = new List<string>(unused);
                    for (int shapeIndex = 0; shapeIndex < shapeCount; shapeIndex++)
                        if (unusedCandidates[shapeIndex]) names.Add(shapes[shapeIndex].Name);
                    report?.Add(OptimizationSeverity.Info, "BLENDSHAPE_UNUSED_REMOVED", mesh.name,
                        "Removed unused BlendShapes: " + FormatNames(names));
                }
            }

            return result;
        }

        private static void RestoreWeights(SkinnedMeshRenderer skin, Mesh optimized, List<StructureShape> shapes,
            float[] weights, bool[] removed, bool[] unused, bool[] frozen, int[] mergeInto)
        {
            if (!skin || !optimized) return;
            int count = Mathf.Min(shapes.Count, weights.Length);
            for (int shapeIndex = 0; shapeIndex < count; shapeIndex++)
            {
                if (removed[shapeIndex] || unused[shapeIndex] || frozen[shapeIndex] || mergeInto[shapeIndex] >= 0)
                    continue;
                int newIndex = optimized.GetBlendShapeIndex(shapes[shapeIndex].Name);
                if (newIndex >= 0) skin.SetBlendShapeWeight(newIndex, weights[shapeIndex]);
            }
        }

        private static bool HasDuplicateNames(List<StructureShape> shapes)
        {
            var names = new HashSet<string>(StringComparer.Ordinal);
            foreach (var shape in shapes)
                if (!names.Add(shape.Name)) return true;
            return false;
        }

        private static string FormatNames(List<string> names)
        {
            if (names == null || names.Count == 0) return string.Empty;
            var builder = new StringBuilder();
            int count = Mathf.Min(names.Count, ReportNameLimit);
            for (int i = 0; i < count; i++)
            {
                if (i > 0) builder.Append(", ");
                builder.Append(names[i]);
            }
            if (names.Count > count) builder.Append($" ほか{names.Count - count}件");
            return builder.ToString();
        }
    }
}
